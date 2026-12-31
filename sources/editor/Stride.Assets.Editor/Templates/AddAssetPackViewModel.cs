// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using Microsoft.TemplateEngine.Abstractions;
using Stride.Assets.Templates;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Assets.Templates;
using Stride.Core.Extensions;
using Stride.Core.Presentation.Collections;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Translation;

namespace Stride.Assets.Editor.Templates;

/// <summary>
/// Where the <em>Add asset pack</em> window finds the packs.
/// </summary>
/// <param name="ProjectPackages">The template packages that the plugins of the project name (see <see cref="ProjectTemplatePackages.Declared"/>).</param>
/// <param name="UseProjectPackages">Makes these packages available (see <see cref="DotNetNewTemplateBridge.UseProjectTemplatePackagesAsync"/>).</param>
/// <param name="GetPacks">Gets the item templates of the packs (see <see cref="DotNetNewTemplateBridge.GetAssetPackTemplatesAsync"/>).</param>
/// <param name="PackageOf">The id of the third-party package a pack comes from, null for Stride's (see <see cref="DotNetNewTemplateBridge.PackageIdOf"/>).</param>
public sealed record AssetPackSource(
    IReadOnlyList<ProjectTemplatePackage> ProjectPackages,
    Func<IReadOnlyList<ProjectTemplatePackage>, CancellationToken, Task<IReadOnlyList<ProjectTemplatePackageState>>> UseProjectPackages,
    Func<Task<IReadOnlyList<ITemplateInfo>>> GetPacks,
    Func<ITemplateInfo, string?> PackageOf)
{
    /// <summary>
    /// The packs of Game Studio's template registry, for a session.
    /// </summary>
    public static AssetPackSource Of(SessionViewModel session) => new(
        ProjectTemplatePackages.Declared(session.AllPackages.Select(x => x.Package)),
        DotNetNewTemplateBridge.UseProjectTemplatePackagesAsync,
        () => DotNetNewTemplateBridge.GetAssetPackTemplatesAsync(),
        DotNetNewTemplateBridge.PackageIdOf);
}

/// <summary>
/// A section of the <em>Add asset pack</em> window: the packs of the project's plugins, or the installed ones.
/// </summary>
/// <param name="Title">The title of the section.</param>
/// <param name="Groups">The packs, in one group per plugin or per template package.</param>
public sealed record AssetPackSectionViewModel(string Title, IReadOnlyList<AssetPackGroupViewModel> Groups);

/// <summary>
/// The <em>Add asset pack</em> window: the packs that can be added to the open project, the package that gets them, and what the
/// last add did.
/// </summary>
public sealed class AddAssetPackViewModel : DispatcherViewModel
{
    // How many files of a refused pack are named
    private const int MaxFilesShown = 10;

    private readonly AssetPackSource source;
    private readonly AssetPackAdder adder;
    private readonly CancellationTokenSource closed = new();

    /// <param name="serviceProvider">The services; <see cref="IDialogService"/> asks.</param>
    /// <param name="session">The open session.</param>
    /// <param name="target">The package to propose, null for the game library of the solution.</param>
    /// <param name="source">Where the packs come from.</param>
    /// <param name="adder">Adds the packs to the session.</param>
    public AddAssetPackViewModel(IViewModelServiceProvider serviceProvider, SessionViewModel session, PackageViewModel? target, AssetPackSource source, AssetPackAdder adder)
        : base(serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(adder);
        this.source = source;
        this.adder = adder;
        AddCommand = new AnonymousTaskCommand(serviceProvider, AddAsync) { IsEnabled = false };
        DependentProperties.Add(nameof(IsLoading), [nameof(IsBusy)]);
        DependentProperties.Add(nameof(IsAdding), [nameof(IsBusy), nameof(CanEdit)]);
        Targets = [.. session.AssetPackTargets];
        SelectedTarget = target is not null && Targets.Contains(target) ? target : FindDefaultTarget(session);
    }

    /// <summary>
    /// The packages of the session that can get a pack.
    /// </summary>
    public IReadOnlyList<PackageViewModel> Targets { get; }

    /// <summary>
    /// The package that gets the packs.
    /// </summary>
    public PackageViewModel? SelectedTarget
    {
        get;
        set => SetValue(ref field, value, UpdateAddCommand);
    }

    /// <summary>
    /// Whether the packs are being looked up: the template packages of the project's plugins may be downloading.
    /// </summary>
    public bool IsLoading
    {
        get;
        private set => SetValue(ref field, value, UpdateAddCommand);
    }

    /// <summary>
    /// Whether packs are being added. The window stays open meanwhile.
    /// </summary>
    public bool IsAdding
    {
        get;
        private set => SetValue(ref field, value, UpdateAddCommand);
    }

    /// <summary>
    /// Whether the window is at work: <see cref="Status"/> and the progress are shown.
    /// </summary>
    public bool IsBusy => IsLoading || IsAdding;

    /// <summary>
    /// Whether the packs and the target can be changed: not while packs are being added.
    /// </summary>
    public bool CanEdit => !IsAdding;

    /// <summary>
    /// What the window is doing, null when it does nothing.
    /// </summary>
    public string? Status
    {
        get;
        private set => SetValue(ref field, value);
    }

    /// <summary>
    /// The progress of the download, from 0 to 1, when its size is known.
    /// </summary>
    public double DownloadProgress
    {
        get;
        private set => SetValue(ref field, value);
    }

    /// <summary>
    /// Whether the progress is not known.
    /// </summary>
    public bool IsProgressUnknown
    {
        get;
        private set => SetValue(ref field, value);
    } = true;

    /// <summary>
    /// What to know about the template packages of the project's plugins: the ones that are not available, with the reason, and
    /// the versions chosen when two plugins name different ones.
    /// </summary>
    public ObservableList<string> PluginLines { get; } = [];

    /// <summary>
    /// The packs, in sections: the ones of the project's plugins first, then the installed ones, Stride's before the others.
    /// </summary>
    public ObservableList<AssetPackSectionViewModel> Sections { get; } = [];

    /// <summary>
    /// The packs of <see cref="Sections"/>, in order.
    /// </summary>
    public IEnumerable<AssetPackViewModel> Packs => Sections.SelectMany(x => x.Groups).SelectMany(x => x.Packs);

    /// <summary>
    /// Whether no pack was found.
    /// </summary>
    public bool HasNoPacks
    {
        get;
        private set => SetValue(ref field, value);
    }

    /// <summary>
    /// What the last add did, one line per pack and per problem.
    /// </summary>
    public ObservableList<string> Result { get; } = [];

    /// <summary>
    /// Adds the ticked packs to <see cref="SelectedTarget"/>, after a question.
    /// </summary>
    public ICommandBase AddCommand { get; }

    /// <summary>
    /// Raised when everything that was ticked has been added: the window closes.
    /// </summary>
    public event EventHandler? Completed;

    private IDialogService Dialogs => ServiceProvider.Get<IDialogService>();

    /// <summary>
    /// Looks up the packs. A template package that is not available gives its line in <see cref="PluginLines"/>.
    /// </summary>
    public async Task LoadAsync()
    {
        IsLoading = true;
        UpdateDownloadStatus();
        TemplateDownloads.Changed += OnDownloadChanged;
        try
        {
            IReadOnlyList<ProjectTemplatePackageState> states = [];
            string? error = null;
            try
            {
                states = await source.UseProjectPackages(source.ProjectPackages, closed.Token);
            }
            catch (Exception e) when (!closed.IsCancellationRequested)
            {
                // The installed packs can still be added
                error = e.Message;
            }
            closed.Token.ThrowIfCancellationRequested();
            var templates = await source.GetPacks();
            closed.Token.ThrowIfCancellationRequested();

            if (error is not null)
                PluginLines.Add(error);
            foreach (var state in states)
            {
                if (state.Package.Note is { } note)
                    PluginLines.Add(note);
                if (!state.Available)
                    PluginLines.Add(string.Format(Tr._p("Message", "{0} {1}, the templates of {2}, is not available: {3}"), state.Package.Id, state.Package.Version, state.Package.DeclaredBy, state.Error));
            }
            ShowPacks(templates, [.. states.Where(x => x.Available).Select(x => x.Package)]);
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested)
        {
            // The window closed
        }
        finally
        {
            TemplateDownloads.Changed -= OnDownloadChanged;
            IsLoading = false;
            Status = null;
        }
    }

    /// <summary>
    /// What <see cref="AddCommand"/> does.
    /// </summary>
    public async Task AddAsync()
    {
        if (!AddCommand.IsEnabled || SelectedTarget is not { } target)
            return;

        Result.Clear();
        IsAdding = true;
        Status = Tr._p("Message", "Preparing the asset packs...");
        IsProgressUnknown = true;
        try
        {
            var ticked = Packs.Where(x => x.IsChecked).ToList();
            using var plan = await adder.PlanAsync(target, [.. ticked.Select(x => x.Template)], closed.Token);
            var refusals = plan.Refused.Select(x => DescribeRefusal(x, target)).ToList();
            if (plan.Ready.Count == 0)
            {
                await Dialogs.MessageBoxAsync(MessageMarkdown.Escape(string.Join("\n", refusals.Prepend(Tr._p("Message", "No asset pack can be added.")))), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (await Dialogs.MessageBoxAsync(MessageMarkdown.Escape(DescribePlan(plan, refusals)), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            Status = string.Format(Tr._p("Message", "Adding the asset packs to {0}..."), target.Name);
            var result = await adder.AddAsync(plan);
            foreach (var added in result.Added)
            {
                foreach (var pack in ticked.Where(x => x.Template == added.Pack))
                    pack.IsChecked = false;
            }
            Result.AddRange(DescribeResult(result, target).Concat(refusals));
            if (result.StoppedBy is null && refusals.Count == 0 && result.Refused.Count == 0 && result.Added.All(x => x.Errors.Count == 0))
                Completed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception e)
        {
            // The files of the packs and of the project, and the template engine
            Result.Add(e.Message);
        }
        finally
        {
            IsAdding = false;
            Status = null;
        }
    }

    /// <inheritdoc/>
    public override void Destroy()
    {
        closed.Cancel();
        TemplateDownloads.Changed -= OnDownloadChanged;
        foreach (var pack in Packs)
            pack.PropertyChanged -= OnPackChanged;
        base.Destroy();
    }

    private PackageViewModel? FindDefaultTarget(SessionViewModel session)
    {
        // The package that 'stride new' would take from the folder of the solution
        var project = !string.IsNullOrEmpty(session.SolutionPath) ? OpenProjectAssetPacks.FindDefaultProject(session.SolutionPath.GetFullDirectory().ToOSPath()) : null;
        return (project is null ? null : Targets.FirstOrDefault(x => x.PackageContainer is SolutionProject container && string.Equals(container.FullPath.ToOSPath(), project, StringComparison.OrdinalIgnoreCase)))
            ?? Targets.FirstOrDefault();
    }

    private void ShowPacks(IReadOnlyList<ITemplateInfo> templates, IReadOnlyList<ProjectTemplatePackage> projectPackages)
    {
        var packs = templates
            .Select(x => new AssetPackViewModel(x, source.PackageOf(x)))
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToLookup(x => x.PackageId ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        // By plugin, then by template package
        var fromPlugins = projectPackages
            .Where(x => packs.Contains(x.Id))
            .OrderBy(x => x.DeclaredBy, StringComparer.OrdinalIgnoreCase)
            .Select(x => new AssetPackGroupViewModel(x.DeclaredBy, [.. packs[x.Id]]))
            .ToList();
        // Stride's packs have an empty id, which comes first
        var installed = packs
            .Where(x => !projectPackages.Any(package => string.Equals(package.Id, x.Key, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => new AssetPackGroupViewModel(x.Key, [.. x]))
            .ToList();

        if (fromPlugins.Count > 0)
            Sections.Add(new AssetPackSectionViewModel(Tr._p("Title", "From this project's plugins"), fromPlugins));
        if (installed.Count > 0)
            Sections.Add(new AssetPackSectionViewModel(Tr._p("Title", "Installed"), installed));
        foreach (var pack in Packs)
            pack.PropertyChanged += OnPackChanged;
        HasNoPacks = Sections.Count == 0;
    }

    private static string DescribePlan(AssetPackAddPlan plan, IReadOnlyList<string> refusals)
    {
        var lines = new List<string> { string.Format(Tr._p("Message", "Add these asset packs to {0}?"), plan.Target.Name) };
        lines.AddRange(plan.Ready.Select(x => x.Pack.Name));
        if (plan.RequirementsToAdd.Count > 0)
        {
            lines.Add(string.Empty);
            lines.AddRange(plan.RequirementsToAdd.Select(x => string.Format(Tr._p("Message", "This also adds {0} {1} to {2}."), x.PackageId, x.Version, plan.Target.Name)));
        }
        if (refusals.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add(Tr._p("Message", "These packs are not added:"));
            lines.AddRange(refusals);
        }
        lines.Add(string.Empty);
        lines.Add(Tr._p("Message", "Adding an asset pack cannot be undone."));
        return string.Join("\n", lines);
    }

    private static IEnumerable<string> DescribeResult(AssetPackAddResult result, PackageViewModel target)
    {
        if (result.StoppedBy is { } requirement)
            yield return string.Format(Tr._p("Message", "No pack is added: {0} {1} could not be added to {2}."), requirement.PackageId, requirement.Version, target.Name);
        foreach (var added in result.Added)
        {
            yield return string.Format(Tr._pn("Message", "{0}: {1} asset added to {2}.", "{0}: {1} assets added to {2}.", added.Assets.Count), added.Pack.Name, added.Assets.Count, target.Name);
            foreach (var error in added.Errors)
                yield return string.Format(Tr._p("Message", "{0} could not be added: {1}"), RelativePath(error.Path, target), error.Error);
        }
        foreach (var refused in result.Refused)
            yield return DescribeRefusal(refused, target);
    }

    private static string DescribeRefusal(RefusedAssetPack refused, PackageViewModel target)
    {
        if (refused.Error is { } error)
            return $"{refused.Pack.Name}: {error}";
        var files = string.Join(", ", refused.Files.Take(MaxFilesShown).Select(x => RelativePath(x, target)));
        return refused.Files.Count > MaxFilesShown
            ? string.Format(Tr._p("Message", "{0} would replace {1} and {2} more files"), refused.Pack.Name, files, refused.Files.Count - MaxFilesShown)
            : string.Format(Tr._p("Message", "{0} would replace {1}"), refused.Pack.Name, files);
    }

    private static string RelativePath(string path, PackageViewModel target)
        => Path.GetRelativePath(target.Package.RootDirectory.ToOSPath(), path).Replace('\\', '/');

    private void UpdateAddCommand()
    {
        AddCommand.IsEnabled = !IsBusy && SelectedTarget is not null && Packs.Any(x => x.IsChecked);
    }

    private void OnPackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AssetPackViewModel.IsChecked))
            UpdateAddCommand();
    }

    private void OnDownloadChanged() => Dispatcher.InvokeAsync(UpdateDownloadStatus).Forget();

    private void UpdateDownloadStatus()
    {
        // The change may come once the packs are listed
        if (!IsLoading)
            return;
        var download = TemplateDownloads.Current;
        Status = download is null ? Tr._p("Message", "Looking for asset packs...") : TemplateDownloads.Describe(download);
        IsProgressUnknown = download?.Fraction is null;
        DownloadProgress = download?.Fraction ?? 0;
    }
}
