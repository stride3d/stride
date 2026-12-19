// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Templates;
using Stride.Core.IO;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Translation;

namespace Stride.Core.Assets.Editor.Components.TemplateDescriptions;

/// <summary>
/// A project to open, in the recent projects of the project selection window.
/// </summary>
public sealed class ExistingProjectViewModel : DispatcherViewModel, ITemplateDescriptionViewModel
{
    private readonly Action<ExistingProjectViewModel> removeAction;
    private string? version;
    private string? versionIcon;
    private string toolTip;

    public ExistingProjectViewModel(IViewModelServiceProvider serviceProvider, UFile path, Action<ExistingProjectViewModel> openAction, Action<ExistingProjectViewModel> removeAction)
        : base(serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(openAction);
        ArgumentNullException.ThrowIfNull(removeAction);
        Path = path;
        toolTip = path.ToOSPath();
        Id = Guid.NewGuid();
        this.removeAction = removeAction;
        OpenCommand = new AnonymousCommand(serviceProvider, () => openAction(this));
        ExploreCommand = new AnonymousTaskCommand(serviceProvider, ExploreAsync);
        CopySolutionPathCommand = new AnonymousTaskCommand(serviceProvider, () => CopyToClipboardAsync(Path.ToOSPath()));
        CopyFolderPathCommand = new AnonymousTaskCommand(serviceProvider, () => CopyToClipboardAsync(Path.GetFullDirectory().ToOSPath()));
        RemoveCommand = new AnonymousCommand(serviceProvider, () => this.removeAction(this));
        Task.Run(ReadVersion);
    }

    public string Name => Path.GetFileNameWithoutExtension() ?? Path.ToString();

    public string Description => Path.ToOSPath();

    public string FullDescription => "";

    public string Group => "";

    public Guid Id { get; }

    public string DefaultOutputName => "";

    /// <summary>
    /// The solution or package file of the project.
    /// </summary>
    public UFile Path { get; }

    /// <summary>
    /// The full Stride version the project references, or null when it is not known.
    /// </summary>
    public string? Version { get => version; private set => SetValue(ref version, value); }

    /// <summary>
    /// The symbol shown after the version when opening the project does more than open it (an upgrade, or no opening at all), or null.
    /// </summary>
    public string? VersionIcon { get => versionIcon; private set => SetValue(ref versionIcon, value); }

    /// <summary>
    /// The tooltip of the project: its path, its Stride version, and what opening it with this editor does.
    /// </summary>
    public string ToolTip { get => toolTip; private set => SetValue(ref toolTip, value); }

    /// <inheritdoc/>
    public UFile? Icon => null;

    /// <inheritdoc/>
    public IReadOnlyList<UFile> Screenshots => [];

    /// <summary>
    /// Opens the project.
    /// </summary>
    public ICommandBase OpenCommand { get; }

    /// <summary>
    /// Shows the project's file in the file manager of the platform.
    /// </summary>
    public ICommandBase ExploreCommand { get; }

    public ICommandBase CopySolutionPathCommand { get; }

    public ICommandBase CopyFolderPathCommand { get; }

    /// <summary>
    /// Removes the project from the recent projects.
    /// </summary>
    public ICommandBase RemoveCommand { get; }

    public TemplateDescription? GetTemplate()
    {
        return null;
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"{nameof(ExistingProjectViewModel)} [{Path}]";
    }

    private void ReadVersion()
    {
        var projectVersion = PackageSessionHelper.GetPackageVersion(Path.ToOSPath());
        Version = projectVersion?.ToString();
        var lines = new List<string> { Path.ToOSPath() };
        if (projectVersion is null)
        {
            lines.Add(Tr._p("Project", "Stride version unknown"));
        }
        else
        {
            lines.Add(string.Format(Tr._p("Project", "Stride {0}"), projectVersion));
            // The rule the editor applies when it loads the project; no upgrader when the Stride assets aren't loaded
            if (AssetRegistry.GetPackageUpgrader("Stride.Engine") is { } upgrader)
            {
                var editorVersion = upgrader.Attribute.UpdatedVersionRange!.MinVersion;
                // The number is normalized to four parts: 4.5.12, not 4.5.12.0
                var editorNumber = editorVersion.Version.ToString(editorVersion.Version.Revision > 0 ? 4 : 3);
                (VersionIcon, var hint) = upgrader.CheckVersion(projectVersion) switch
                {
                    ProjectVersionStatus.Upgrade => ("↑", string.Format(Tr._p("Project", "Opening upgrades it to {0}"), editorVersion)),
                    ProjectVersionStatus.Switch => ("⇄", string.Format(Tr._p("Project", "Opening switches it to {0} (both are builds of {1})"), editorVersion, editorNumber)),
                    ProjectVersionStatus.Downgrade => ("↓", string.Format(Tr._p("Project", "Opening moves it back to the older {0}"), editorVersion)),
                    ProjectVersionStatus.TooNew => ("⚠", string.Format(Tr._p("Project", "This editor doesn't open it: it needs Stride {0} or newer"), projectVersion)),
                    ProjectVersionStatus.TooOld => ("⚠", Tr._p("Project", "This editor doesn't open it: it is too old to upgrade")),
                    _ => ((string?)null, Tr._p("Project", "The version of this editor: opens as it is")),
                };
                lines.Add(hint);
            }
        }
        ToolTip = string.Join(Environment.NewLine, lines);
    }

    private async Task ExploreAsync()
    {
        try
        {
            var explorer = ServiceProvider.TryGet<IFileExplorerService>() ?? new FileExplorerService();
            await explorer.ShowFileAsync(Path.ToOSPath());
        }
        catch (Exception)
        {
            // We don't provide feedback when the file manager cannot be started.
        }
    }

    private async Task CopyToClipboardAsync(string text)
    {
        try
        {
            if (ServiceProvider.TryGet<IClipboardService>() is { } clipboard)
                await clipboard.SetTextAsync(text);
        }
        catch (Exception)
        {
            // We don't provide feedback when copying fails.
        }
    }
}
