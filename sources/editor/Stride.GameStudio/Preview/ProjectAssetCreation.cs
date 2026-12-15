using System.Reflection;
using System.Runtime.CompilerServices;
using Stride.Core;
using Stride.Core.Assets.Editor.Components.TemplateDescriptions.ViewModels;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Services;
using Stride.Assets.Presentation.Templates;
using Microsoft.CodeAnalysis.CSharp;

namespace Stride.GameStudio.Preview;

/// <summary>Routes the shared Asset View/Solution Explorer creation command through the physical folder mapping.</summary>
internal sealed class ProjectAssetCreation : IDisposable
{
    private readonly AssetCollectionViewModel view;
    private readonly Func<Type, DirectoryBaseViewModel, DirectoryBaseViewModel> resolve;
    private readonly FieldInfo actionField = typeof(AnonymousCommand<ITemplateDescriptionViewModel>)
        .GetField("action", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private readonly Action<ITemplateDescriptionViewModel> original, wrapped;
    private readonly FieldInfo dialogActionField = typeof(AnonymousCommand).GetField("action", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private readonly Action<object> originalDialog, wrappedDialog;
    private readonly ScriptNamespaces scriptNamespaces;

    internal ProjectAssetCreation(AssetCollectionViewModel view,
        Func<Type, DirectoryBaseViewModel, DirectoryBaseViewModel> resolve)
    {
        this.view = view;
        this.resolve = resolve;
        scriptNamespaces = new ScriptNamespaces(view.Session);
        original = (Action<ITemplateDescriptionViewModel>)actionField.GetValue(view.RunAssetTemplateCommand)!;
        // Retain the native command object, enablement, bindings and asynchronous exception handling.
        var command = new AnonymousTaskCommand<ITemplateDescriptionViewModel>(view.ServiceProvider, Run);
        wrapped = (Action<ITemplateDescriptionViewModel>)actionField.GetValue(command)!;
        actionField.SetValue(view.RunAssetTemplateCommand, wrapped);
        originalDialog = (Action<object>)dialogActionField.GetValue(view.ShowAddAssetDialogCommand)!;
        var dialogCommand = new AnonymousTaskCommand(view.ServiceProvider, ShowDialog);
        wrappedDialog = (Action<object>)dialogActionField.GetValue(dialogCommand)!;
        dialogActionField.SetValue(view.ShowAddAssetDialogCommand, wrappedDialog);
        TemplateManager.Register(scriptNamespaces);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InvokeAddAssetTemplate")]
    private static extern Task<List<AssetViewModel>> Create(AssetCollectionViewModel view, LoggerResult logger,
        string name, DirectoryBaseViewModel directory, TemplateAssetDescription template,
        IList<UFile>? files, PropertyContainer? customParameters);

    private Task Run(ITemplateDescriptionViewModel template)
    {
        var folders = view.GetSelectedDirectories(false);
        if (folders.Count != 1 || template?.GetTemplate() is not TemplateAssetDescription description)
        {
            original(template!);
            return Task.CompletedTask;
        }
        var selected = folders.Single();
        var target = resolve(description.GetAssetType(), selected);
        if (target == selected)
        {
            original(template);
            return Task.CompletedTask;
        }
        var name = description.RequireName ? description.DefaultOutputName ?? description.AssetTypeName : string.Empty;
        return Create(view, new LoggerResult(), name, target, description, null, null);
    }

    private async Task ShowDialog()
    {
        var folders = view.GetSelectedDirectories(false);
        if (folders.Count != 1)
        {
            originalDialog(null!);
            return;
        }
        var dialog = view.ServiceProvider.Get<IEditorDialogService>().CreateAddAssetDialog(view.Session, folders.Single());
        if (await dialog.ShowModal() == DialogResult.Ok && dialog.SelectedTemplate is { } template)
            await Run(template);
    }

    public void Dispose()
    {
        TemplateManager.Unregister(scriptNamespaces);
        if (ReferenceEquals(actionField.GetValue(view.RunAssetTemplateCommand), wrapped))
            actionField.SetValue(view.RunAssetTemplateCommand, original);
        if (ReferenceEquals(dialogActionField.GetValue(view.ShowAddAssetDialogCommand), wrappedDialog))
            dialogActionField.SetValue(view.ShowAddAssetDialogCommand, originalDialog);
    }

    // Physical folders such as "Class Files" cannot be used verbatim in a C# namespace.
    private sealed class ScriptNamespaces(SessionViewModel session) : ScriptTemplateGenerator
    {
        protected override Task<bool> PrepareAssetCreation(AssetTemplateGeneratorParameters parameters)
        {
            if (SyntaxFactory.ParseName(parameters.Namespace).ContainsDiagnostics &&
                session.LocalPackages.OfType<ProjectViewModel>().FirstOrDefault(p => p.Package == parameters.Package) is { } project)
                parameters.Namespace = project.RootNamespace;
            return base.PrepareAssetCreation(parameters);
        }
    }
}
