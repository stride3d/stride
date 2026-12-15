// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.RegularExpressions;
using Stride.Assets.Templates;
using Stride.Core.Presentation.Collections;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;

namespace Stride.Assets.Editor.Templates;

/// <summary>
/// The <em>Template packages</em> window of the start screen: the third-party template packages Game Studio found, and adding
/// one (from a .nupkg file, or by package id) or removing one. The checks, the texts and the install are the ones of
/// <c>stride template</c> (<see cref="TemplatePackageInstaller"/>); after each change the packages are scanned again, so the
/// start screen shows the new templates without a restart.
/// </summary>
public sealed class TemplatePackagesViewModel : DispatcherViewModel
{
    private readonly TemplatePackageInstaller installer;
    private readonly Func<Task<IReadOnlyList<ThirdPartyTemplatePackage>>> rescan;

    /// <param name="serviceProvider">The services; <see cref="IDialogService"/> asks and picks the files.</param>
    /// <param name="installer">Adds and removes the packages.</param>
    /// <param name="current">The packages found by the last scan (see <see cref="DotNetNewTemplateBridge.ThirdPartyPackages"/>).</param>
    /// <param name="rescan">Scans again and gets what was found (see <see cref="DotNetNewTemplateBridge.RescanThirdPartyAsync"/>).</param>
    public TemplatePackagesViewModel(IViewModelServiceProvider serviceProvider, TemplatePackageInstaller installer,
        Func<IReadOnlyList<ThirdPartyTemplatePackage>> current, Func<Task<IReadOnlyList<ThirdPartyTemplatePackage>>> rescan)
        : base(serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(installer);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(rescan);
        this.installer = installer;
        this.rescan = rescan;
        AddFromFileCommand = new AnonymousTaskCommand(serviceProvider, AddFromFileAsync);
        AddByIdCommand = new AnonymousTaskCommand(serviceProvider, AddByIdAsync);
        LoadVersionsCommand = new AnonymousTaskCommand(serviceProvider, LoadVersionsAsync);
        DependentProperties.Add(nameof(IsBusy), [nameof(IsIdle)]);
        ShowPackages(current());
    }

    /// <summary>
    /// One row per third-party template package found, by id.
    /// </summary>
    public ObservableList<TemplatePackageRowViewModel> Packages { get; } = [];

    /// <summary>
    /// Whether a package was found (else the window says there is none).
    /// </summary>
    public bool HasPackages
    {
        get;
        private set => SetValue(ref field, value);
    }

    /// <summary>
    /// The package id to add with <see cref="AddByIdCommand"/>. Another id clears <see cref="Versions"/>.
    /// </summary>
    public string? PackageId
    {
        get;
        set
        {
            if (!SetValue(ref field, value))
                return;
            Versions.Clear();
            SelectedVersion = null;
        }
    }

    /// <summary>
    /// The versions of <see cref="PackageId"/> in the package sources, newest first, once <see cref="LoadVersionsCommand"/>
    /// has listed them.
    /// </summary>
    public ObservableList<TemplatePackageVersionChoice> Versions { get; } = [];

    /// <summary>
    /// The version to add with <see cref="AddByIdCommand"/>: after <see cref="LoadVersionsCommand"/>, the one taken when
    /// none is chosen; null for that same choice, made when the package is added.
    /// </summary>
    public TemplatePackageVersionChoice? SelectedVersion
    {
        get;
        set => SetValue(ref field, value);
    }

    /// <summary>
    /// Whether <see cref="LoadVersionsCommand"/> is listing the versions. Adding stays possible meanwhile.
    /// </summary>
    public bool IsLoadingVersions
    {
        get;
        private set => SetValue(ref field, value);
    }

    /// <summary>
    /// Whether a package is being added or removed.
    /// </summary>
    public bool IsBusy
    {
        get;
        private set => SetValue(ref field, value);
    }

    /// <summary>
    /// The opposite of <see cref="IsBusy"/>, for the views (the buttons are enabled while idle).
    /// </summary>
    public bool IsIdle => !IsBusy;

    /// <summary>
    /// The error of the last add or remove, or null.
    /// </summary>
    public string? Error
    {
        get;
        private set => SetValue(ref field, value);
    }

    /// <summary>
    /// Picks a .nupkg file and adds it.
    /// </summary>
    public ICommandBase AddFromFileCommand { get; }

    /// <summary>
    /// Adds <see cref="PackageId"/> (at <see cref="SelectedVersion"/>, when one is selected) from the configured package sources.
    /// </summary>
    public ICommandBase AddByIdCommand { get; }

    /// <summary>
    /// Lists the versions of <see cref="PackageId"/> in <see cref="Versions"/>, unless they are listed already.
    /// </summary>
    public ICommandBase LoadVersionsCommand { get; }

    private IDialogService Dialogs => ServiceProvider.Get<IDialogService>();

    /// <summary>
    /// What <see cref="AddFromFileCommand"/> does.
    /// </summary>
    public async Task AddFromFileAsync()
    {
        var file = await Dialogs.OpenFilePickerAsync(null, [new FilePickerFilter("NuGet packages") { Patterns = ["*.nupkg"] }]);
        if (file is null)
            return;
        await AddAsync(() => Task.FromResult(installer.InspectFile(file.ToOSPath())));
    }

    /// <summary>
    /// What <see cref="AddByIdCommand"/> does.
    /// </summary>
    public async Task AddByIdAsync()
    {
        if (string.IsNullOrWhiteSpace(PackageId))
            return;
        var id = PackageId.Trim();
        var version = SelectedVersion?.Version;
        await AddAsync(() => installer.FindByIdAsync(id, version));
    }

    /// <summary>
    /// What <see cref="LoadVersionsCommand"/> does: the versions as the sources list them (nothing is downloaded), each
    /// with the Stride version it was made for and whether it can be added, and the one the installer takes when none is
    /// chosen selected. Versions that come back after <see cref="PackageId"/> changed are dropped.
    /// </summary>
    public async Task LoadVersionsAsync()
    {
        if (string.IsNullOrWhiteSpace(PackageId) || Versions.Count > 0 || IsLoadingVersions)
            return;
        var id = PackageId;
        Error = null;
        IsLoadingVersions = true;
        try
        {
            // Off the UI thread: a source can take a while to answer
            var found = await Task.Run(() => installer.ListVersionsAsync(id.Trim()));
            await Dispatcher.InvokeAsync(() =>
            {
                if (PackageId != id)
                    return;
                var chosen = installer.ChooseVersion(found);
                Versions.AddRange(found.Select(package => new TemplatePackageVersionChoice(package, installer.Refusal(package))));
                SelectedVersion = Versions.First(choice => choice.Version == chosen.Version);
            });
        }
        catch (Exception e)
        {
            // The installer's own errors, and the sources' (NuGet reports an unreachable source with its own types)
            if (PackageId == id)
                Error = e.Message;
        }
        finally
        {
            IsLoadingVersions = false;
        }
    }

    internal async Task RemoveAsync(TemplatePackageRowViewModel row)
    {
        // A Remove clicked while an add or a remove runs
        if (IsBusy)
            return;
        TemplatePackageRemoval removal;
        Error = null;
        IsBusy = true;
        try
        {
            // Lists the installed packages, which reads every nuspec of the global packages folder
            removal = await Task.Run(() => installer.PlanRemoval(row.Id));
        }
        catch (Exception e)
        {
            Error = e.Message;
            return;
        }
        finally
        {
            IsBusy = false;
        }
        if (removal.Kind != TemplatePackageRemovalKind.Uninstall)
        {
            await Dialogs.MessageBoxAsync(AsMarkdown(removal.Message), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (await Dialogs.MessageBoxAsync(AsMarkdown(removal.Message), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await RunAsync(() => installer.RemoveAsync(removal));
    }

    private async Task AddAsync(Func<Task<TemplatePackageInfo>> find)
    {
        TemplatePackageInfo package;
        Error = null;
        IsBusy = true;
        try
        {
            package = await find();
        }
        catch (Exception e)
        {
            // The installer's own errors, and the sources' (NuGet reports an unreachable source with its own types): the
            // command would leave any other one unhandled
            Error = e.Message;
            return;
        }
        finally
        {
            IsBusy = false;
        }

        try
        {
            if (installer.Refusal(package) is { } refusal)
            {
                await Dialogs.MessageBoxAsync(AsMarkdown(refusal), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (await Dialogs.MessageBoxAsync(AsMarkdown(installer.Confirmation(package)), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            await RunAsync(() => installer.AddAsync(package));
        }
        finally
        {
            TemplatePackageInstaller.Discard(package);
        }
    }

    /// <summary>
    /// Runs an add or a remove, then scans again; a failure goes in <see cref="Error"/>.
    /// </summary>
    private async Task RunAsync(Func<Task> change)
    {
        Error = null;
        IsBusy = true;
        try
        {
            // Off the UI thread: the package store and the scan wait for locks that a content download can hold
            await Task.Run(change);
            var found = await Task.Run(rescan);
            await Dispatcher.InvokeAsync(() => ShowPackages(found));
        }
        catch (Exception e)
        {
            // The installer's errors, and NuGet's own exception types when it adds or removes a package
            Error = e.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// The installer's plain text (shared with <c>stride template</c>) as the Markdown the message box shows: the
    /// characters of Markdown's markup escaped (an id or a path may hold them), and each line kept with a hard line break.
    /// </summary>
    private static string AsMarkdown(string text)
    {
        var escaped = Regex.Replace(text.ReplaceLineEndings("\n"), @"[\\`*_\[\]<>]", @"\$0");
        return Regex.Replace(escaped, @"(?<!\n)\n(?!\n)", "  \n");
    }

    private void ShowPackages(IReadOnlyList<ThirdPartyTemplatePackage> packages)
    {
        Packages.Clear();
        Packages.AddRange(packages.Select(package => new TemplatePackageRowViewModel(ServiceProvider, package, this)));
        HasPackages = Packages.Count > 0;
    }
}

/// <summary>
/// One version of the package id typed in the <em>Template packages</em> window, as the package sources list it.
/// </summary>
public sealed class TemplatePackageVersionChoice
{
    /// <param name="package">The version as the sources list it.</param>
    /// <param name="refusal">Why it cannot be added (see <see cref="TemplatePackageInstaller.Refusal"/>), or null.</param>
    public TemplatePackageVersionChoice(TemplatePackageInfo package, string? refusal)
    {
        ArgumentNullException.ThrowIfNull(package);
        Version = package.Version;
        Label = package.MarkerFloor is { } marker ? $"{package.Version} (Stride {marker})" : $"{package.Version} (engine version unknown)";
        Refusal = refusal;
    }

    /// <summary>
    /// The package version.
    /// </summary>
    public Core.PackageVersion Version { get; }

    /// <summary>
    /// The version and the Stride version it was made for: "1.1.0 (Stride 4.5.0)".
    /// </summary>
    public string Label { get; }

    /// <summary>
    /// Why this version cannot be added, or null.
    /// </summary>
    public string? Refusal { get; }

    /// <summary>
    /// Whether this version can be added (it has no <see cref="Refusal"/>).
    /// </summary>
    public bool CanAdd => Refusal is null;
}

/// <summary>
/// One package of the <em>Template packages</em> window.
/// </summary>
public sealed class TemplatePackageRowViewModel : DispatcherViewModel
{
    private readonly TemplatePackagesViewModel owner;

    internal TemplatePackageRowViewModel(IViewModelServiceProvider serviceProvider, ThirdPartyTemplatePackage package, TemplatePackagesViewModel owner)
        : base(serviceProvider)
    {
        this.owner = owner;
        var candidate = package.Package;
        Id = candidate.Id;
        Version = candidate.Version.ToString();
        Authors = candidate.Authors;
        License = candidate.License;
        Contents = package.Installed ? TemplatePackageInstaller.DescribeContents(package.GameTemplates, package.AssetPacks) : null;
        Engine = candidate.MarkerFloor is { } marker ? $"Made for Stride {marker}" : "Engine version unknown";
        CanRemove = candidate.LocalFolderSource is null;
        Note = package.ConflictPackage is not null
            ? $"Not shown: a template has the same identity as one of {package.ConflictPackage}."
            : candidate.LocalFolderSource is { } folder ? TemplatePackageInstaller.LocalFolderMessage(candidate.Id, folder) : null;
        RemoveCommand = new AnonymousTaskCommand(serviceProvider, RemoveAsync);
    }

    public string Id { get; }

    public string Version { get; }

    public string Authors { get; }

    /// <summary>
    /// The licence expression or URL, null when the package gives none.
    /// </summary>
    public string? License { get; }

    /// <summary>
    /// The engine version the package was made for, or "Engine version unknown" when it names none.
    /// </summary>
    public string Engine { get; }

    /// <summary>
    /// "1 game template, 2 asset packs"; null when the package is not shown.
    /// </summary>
    public string? Contents { get; }

    /// <summary>
    /// Why the package is not shown, or the local-folder source it is found in; null for neither.
    /// </summary>
    public string? Note { get; }

    public bool HasNote => Note is not null;

    /// <summary>
    /// Whether the package can be removed: not for a package of a local-folder source, whose files Game Studio does not delete.
    /// </summary>
    public bool CanRemove { get; }

    /// <summary>
    /// Asks, then removes every version of the package from the global packages folder.
    /// </summary>
    public ICommandBase RemoveCommand { get; }

    /// <summary>
    /// What <see cref="RemoveCommand"/> does.
    /// </summary>
    public Task RemoveAsync() => owner.RemoveAsync(this);
}
