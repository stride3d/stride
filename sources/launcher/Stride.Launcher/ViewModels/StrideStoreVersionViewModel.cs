// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Stride.Core;
using Stride.Core.Extensions;
using Stride.Core.Packages;
using Stride.Core.Presentation.Collections;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Services;
using Stride.Launcher.Assets.Localization;
using Stride.Launcher.Services;

namespace Stride.Launcher.ViewModels;

/// <summary>
/// An implementation of the <see cref="StrideVersionViewModel"/> that represents an official release coming from the store.
/// </summary>
public sealed class StrideStoreVersionViewModel : StrideVersionViewModel
{
    public const string PrerequisitesInstaller = @"Bin\Prerequisites\install-prerequisites.exe";

    /// <summary>
    /// The build this row offers by default: to install, or to update its newest installed build to (<see cref="OfferedBuild"/>).
    /// </summary>
    internal NugetServerPackage LatestServerPackage;
    // The builds of this row on the feed, newest first
    private IReadOnlyList<NugetServerPackage> serverBuilds = [];
    private ReleaseNotesViewModel releaseNotes;

    /// <summary>
    /// Initializes a new instance of the <see cref="StrideStoreVersionViewModel"/>
    /// </summary>
    /// <param name="launcher"></param>
    /// <param name="store"></param>
    /// <param name="localPackage"></param>
    /// <param name="major"></param>
    /// <param name="minor"></param>
    /// <param name="channel">The builds of the major.minor the version holds (<see cref="StrideVersionViewModel.Channel"/>).</param>
    internal StrideStoreVersionViewModel(MainViewModel launcher, NugetStore store, NugetLocalPackage? localPackage, string packageId, int major, int minor, string channel = "")
        : base(launcher, store, localPackage, packageId, major, minor, channel)
    {
        WhatsNewCommand = new AnonymousTaskCommand(ServiceProvider, ShowWhatsNew);
        FetchReleaseNotes();
        FetchDocumentation();
    }

    /// <summary>
    /// Gets the command that shows, for a nightly row (which has no release notes), the changes on GitHub: to the newest
    /// nightly, from the newest installed nightly, else from the newest release or prerelease before it.
    /// </summary>
    public CommandBase WhatsNewCommand { get; }

    /// <summary>
    /// Gets the tooltip of <see cref="WhatsNewCommand"/>, which names the builds it compares. Refreshed by
    /// <see cref="UpdateWhatsNewToolTip"/> once the versions are listed (the start can be in another row).
    /// </summary>
    public string WhatsNewToolTip => GetWhatsNewRange(out _, out _) switch
    {
        { From: { } from } r => string.Format(Strings.ToolTipWhatsNewSince, r.To, from),
        { } r => string.Format(Strings.ToolTipWhatsNew, r.To),
        null => string.Empty,
    };

    internal void UpdateWhatsNewToolTip() => OnPropertyChanged(nameof(WhatsNewToolTip));

    private (PackageVersion? From, PackageVersion To)? GetWhatsNewRange(out List<StrideStoreAlternateVersionViewModel> builds, out List<StrideStoreAlternateVersionViewModel> releases)
    {
        builds = AlternateVersions.ToList();
        // The releases and prereleases of every line, installed or on the feed (local builds have rows of their own)
        releases = Launcher.StrideVersions.OfType<StrideStoreVersionViewModel>().Where(x => x.IsReleaseChannel)
            .SelectMany(x => x.AlternateVersions).ToList();
        return ChooseWhatsNewRange(builds.Select(x => (x.Version, Installed: x.LocalPackage is not null, OnFeed: x.ServerPackage is not null)),
            releases.Select(x => x.Version));
    }

    private async Task ShowWhatsNew()
    {
        if (GetWhatsNewRange(out var builds, out var releases) is not { } r)
            return;

        var to = await GetCommit(builds.First(x => x.Version == r.To));
        var from = r.From is { } fromVersion ? await GetCommit(builds.Concat(releases).First(x => x.Version == fromVersion)) : null;
        if (to is null)
            return;
        Launcher.OpenUrlCommand.Execute(from is not null ? $"{RepositoryUrl}/compare/{from}...{to}" : $"{RepositoryUrl}/commits/{to}");
    }

    private const string RepositoryUrl = "https://github.com/stride3d/stride";

    // The commit a build was made from: in its nuspec, the installed one or else the one on its feed
    private async Task<string?> GetCommit(StrideStoreAlternateVersionViewModel build)
    {
        if (build.LocalPackage?.RepositoryCommit is { } commit)
            return commit;
        return build.ServerPackage is { } serverPackage ? await Store.GetRepositoryCommitAsync(serverPackage, CancellationToken.None) : null;
    }

    /// <summary>
    /// Chooses the builds whose changes "What's new" shows: to the newest nightly on the feed (else the newest installed),
    /// from the newest installed nightly when it's older, else from the newest release or prerelease before it (of any
    /// line, never a local build: 4.4.0 for a 4.5.0 nightly before the first 4.5 prerelease), else from the nightly before
    /// it; no "from" when there's none of them.
    /// </summary>
    internal static (PackageVersion? From, PackageVersion To)? ChooseWhatsNewRange(IEnumerable<(PackageVersion Version, bool Installed, bool OnFeed)> builds, IEnumerable<PackageVersion> releases)
    {
        var ordered = builds.OrderByDescending(x => x.Version).ToList();
        if (ordered.Count == 0)
            return null;
        var to = ordered.FirstOrDefault(x => x.OnFeed) is { Version: not null } onFeed ? onFeed.Version : ordered[0].Version;
        var from = ordered.FirstOrDefault(x => x.Installed && x.Version < to).Version
            ?? releases.Where(x => !x.IsLocalBuild && !x.IsNightly && x < to).Max()
            ?? ordered.FirstOrDefault(x => x.Version < to).Version;
        return (from, to);
    }

    /// <summary>
    /// Checks whether the latest available package is from a remote repository (i.e. NuGet).
    /// </summary>
    public bool IsLatestPackageRemote
    {
        get
        {
            return (LatestServerPackage?.Source is not null) && Uri.IsWellFormedUriString(LatestServerPackage.Source, UriKind.Absolute);
        }
    }

    /// <summary>
    /// Checks whether the latest available package is from a local repository (i.e. disk).
    /// </summary>
    public bool IsLatestPackageLocal
    {
        get
        {
            return (LatestServerPackage?.Source is not null) && (Directory.Exists(LatestServerPackage.Source));
        }
    }

    /// <summary>
    /// Gets the full name of this version, including revision number and special revision string.
    /// </summary>
    /// <remarks>If this version is installed, it will use the name of the installed version. Otherwise, it will use the name of the latest version available on the server.</remarks>
    public override string FullName
    {
        get
        {
            var result = Version?.ToString() ?? "Unknown";
            //if (ServerPackage is not null)
            //    result += $" ({ServerPackage.Source})";
            return result;
        }
    }

    /// <summary>
    /// Gets the full name of this version on the server.
    /// </summary>
    public string ServerVersionFullName => ServerPackage?.Version?.ToString() ?? "";

    /// <summary>
    /// Gets the text of this version in the list: its name, and whether it isn't installed or has an update. A build
    /// chosen in the alternate versions is named in full (4.4.0-beta7), as the row is then about that build; a nightly
    /// by its X.Y.Z and its date (4.5.3 · Nov 14).
    /// </summary>
    public string Label
    {
        get
        {
            // The default build: the newest installed, else the newest on the server
            var defaultBuild = AlternateVersions.Where(x => x.LocalPackage is not null).MaxBy(x => x.Version)?.Version ?? LatestServerPackage?.Version;
            var chosenBuild = Version is not null && defaultBuild is not null && !Version.Equals(defaultBuild);
            // A chosen dated build by its X.Y.Z and its date: its whole version would be cut before the date in the row
            var buildName = VersionCaption.ShortDatedName(PackageSimpleName, Version) ?? $"{PackageSimpleName} {Version}";
            var name = string.Format(Strings.VersionButton, chosenBuild ? buildName : ListName);
            if (!CanDelete)
                return $"{name} {Strings.VersionButtonUninstalled}";
            // Chosen on purpose: an update of it isn't news
            if (chosenBuild)
                return name;
            // From a beta, an update to a release is told apart: the badge says the row is on a beta
            if (CanBeDownloaded && IsLatestPackageRemote)
                return $"{name} {(IsBetaVersion(LocalPackage?.Version) && IsReleaseVersion(ServerPackage?.Version) ? Strings.VersionButtonReleaseAvailable : Strings.VersionButtonUpdateAvailable)}";
            if (CanBeDownloaded && IsLatestPackageLocal)
                return $"{name} {Strings.VersionButtonLocalUpdateAvailable}";
            return name;
        }
    }

    public ObservableList<StrideStoreAlternateVersionViewModel> AlternateVersions { get; } = [];

    // All local install paths for this major.minor slot across every package ID (WPF, Avalonia, …).
    // Populated by UpdateLocalPackage from the full NuGet package group; used by GetAllInstalledPaths.
    private List<string> _allLocalPackagePaths = [];

    /// <inheritdoc/>
    /// <remarks>
    /// Returns the install paths of every locally-installed package that belongs to this
    /// major.minor version slot (e.g. both <c>Stride.GameStudio</c> and
    /// <c>Stride.GameStudio.Avalonia.Desktop</c> at 4.3.1). The paths are captured
    /// from the raw NuGet package group in <see cref="UpdateLocalPackage"/> before
    /// <see cref="UpdateAlternateVersions"/> collapses same-version entries.
    /// </remarks>
    protected override IEnumerable<string> GetAllInstalledPaths() => _allLocalPackagePaths;

    /// <summary>
    /// Gets the release notes associated to this version.
    /// </summary>
    public ReleaseNotesViewModel ReleaseNotes { get { return releaseNotes; } private set { SetValue(ref releaseNotes, value); } }

    /// <summary>
    /// Gets the collection of <see cref="DocumentationPageViewModel"/> associated with this version.
    /// </summary>
    public ObservableList<DocumentationPageViewModel> DocumentationPages { get; } = [];

    /// <summary>
    /// Gets the full version of the local package if it exists, or the server package.
    /// </summary>
    /// <value>The version.</value>
    public PackageVersion Version => LocalPackage is not null ? LocalPackage.Version : ServerPackage?.Version;

    /// <summary>
    /// Updates the local package of this version.
    /// </summary>
    /// <param name="package">The local package corresponding to this version.</param>
    internal void UpdateLocalPackage(NugetLocalPackage? package, IEnumerable<NugetLocalPackage>? alternateVersions)
    {
        OnPropertyChanging(nameof(FullName), nameof(Version), nameof(IsBeta));
        LocalPackage = package;
        OnPropertyChanged(nameof(FullName), nameof(Version), nameof(IsBeta));
        Dispatcher.Invoke(UpdateStatus);

        // Always refresh companion paths for the current version by querying the store
        // directly. This works both on initial load (alternateVersions != null) and when
        // the user selects an alternate patch version (alternateVersions == null).
        if (package is not null)
        {
            var paths = new List<string>();
            foreach (var id in Store.MainPackageIds)
            {
                var installedPath = Store.GetInstalledPath(id, package.Version);
                if (Directory.Exists(installedPath) && !paths.Contains(installedPath))
                    paths.Add(installedPath);
            }
            _allLocalPackagePaths = paths;
        }
        else
        {
            _allLocalPackagePaths = [];
        }

        if (alternateVersions is not null)
        {
            Dispatcher.Invoke(() =>
            {
                UpdateAlternateVersions(alternateVersions, (alternateVersionViewModel, alternateVersion) =>
                {
                    if (alternateVersion is null && alternateVersionViewModel.ServerPackage is null)
                        AlternateVersions.Remove(alternateVersionViewModel);
                    else
                        alternateVersionViewModel.UpdateLocalPackage(alternateVersion);
                });
                // The label names the default build, which depends on the installed ones
                OnPropertyChanging(nameof(Label));
                OnPropertyChanged(nameof(Label));
            });
        }
        Dispatcher.Invoke(UpdateAvailableEditors);
    }

    /// <summary>
    /// Updates the builds of this version on the feed, and offers the one <see cref="OfferedBuild"/> chooses for its newest installed build.
    /// </summary>
    /// <param name="builds">The builds of this version on the feed, newest first.</param>
    internal void UpdateServerPackages(IReadOnlyList<NugetServerPackage> builds)
    {
        serverBuilds = builds;
        OnPropertyChanging(nameof(IsLatestPackageRemote), nameof(IsLatestPackageLocal));
        LatestServerPackage = OfferedBuild(LocalPackage?.Version);
        OnPropertyChanged(nameof(IsLatestPackageRemote), nameof(IsLatestPackageLocal));
        UpdateServerPackage(LatestServerPackage, builds);
    }

    /// <summary>
    /// Gets the build of the feed this version offers to install, or to update <paramref name="installed"/> to (<see cref="ChooseOfferedVersion"/>).
    /// </summary>
    internal NugetServerPackage? OfferedBuild(PackageVersion? installed)
        => ChooseOfferedVersion(installed, serverBuilds.Select(x => x.Version)) is { } version ? serverBuilds.First(x => x.Version == version) : null;

    /// <summary>
    /// Chooses the build a row offers to install, or to update <paramref name="installed"/> to: the newest release, as betas
    /// come out between releases and are chosen on purpose in the alternate versions, and a local build on the dev feed
    /// isn't one. The newest build when <paramref name="installed"/> isn't a release (a beta, which follows the betas, or a
    /// local build), or when there's no release yet. A nightly row offers its newest nightly.
    /// </summary>
    internal static PackageVersion? ChooseOfferedVersion(PackageVersion? installed, IEnumerable<PackageVersion> builds)
    {
        var all = builds.ToList();
        var newest = all.Max();
        return installed is not null && !IsReleaseVersion(installed) ? newest : all.Where(IsReleaseVersion).Max() ?? newest;
    }

    /// <summary>
    /// Gets whether the build of this row (<see cref="Version"/>) is a beta, which has a badge in the list.
    /// </summary>
    public bool IsBeta => IsBetaVersion(Version);

    /// <summary>
    /// Updates the server package of this version.
    /// </summary>
    /// <param name="package">The server package corresponding to this version.</param>
    internal void UpdateServerPackage(NugetServerPackage package, IEnumerable<NugetServerPackage> alternateVersions)
    {
        OnPropertyChanging(nameof(FullName), nameof(Version), nameof(IsBeta));
        ServerPackage = package;
        OnPropertyChanged(nameof(FullName), nameof(Version), nameof(IsBeta));

        Dispatcher.Invoke(UpdateStatus);
        if (alternateVersions is not null)
        {
            Dispatcher.Invoke(() =>
            {
                UpdateAlternateVersions(alternateVersions, (alternateVersionViewModel, alternateVersion) =>
                {
                    if (alternateVersion is null && alternateVersionViewModel.LocalPackage is null)
                        AlternateVersions.Remove(alternateVersionViewModel);
                    else
                        alternateVersionViewModel.UpdateServerPackage(alternateVersion);
                });
                OnPropertyChanging(nameof(Label));
                OnPropertyChanged(nameof(Label));
            });
        }
    }

    private void UpdateAlternateVersions<T>(IEnumerable<T> alternateVersions, Action<StrideStoreAlternateVersionViewModel, T> updateAction) where T : NugetPackage
    {
        var updatedViewModels = new HashSet<StrideStoreAlternateVersionViewModel>();
        foreach (var alternateVersion in alternateVersions)
        {

            int index = AlternateVersions.IndexOf(x => x.Version == alternateVersion.Version);
            StrideStoreAlternateVersionViewModel alternateVersionViewModel;
            if (index < 0)
            {
                // If not, add it: newest first, as in the list of versions
                alternateVersionViewModel = new(this);
                var insertAt = AlternateVersions.IndexOf(x => x.Version < alternateVersion.Version);
                if (insertAt < 0)
                    AlternateVersions.Add(alternateVersionViewModel);
                else
                    AlternateVersions.Insert(insertAt, alternateVersionViewModel);
            }
            else
            {
                // If yes, update it and remove it from the list of old version
                alternateVersionViewModel = AlternateVersions[index];
            }

            updateAction(alternateVersionViewModel, alternateVersion);
            updatedViewModels.Add(alternateVersionViewModel);
        }

        // Update versions that are not installed locally anymore
        foreach (var alternateVersionViewModel in AlternateVersions.Where(x => !updatedViewModels.Contains(x)).ToList())
        {
            updateAction(alternateVersionViewModel, null);
        }
    }

    internal async Task RunPrerequisitesInstaller()
    {
        // Only used for older packages
        if (ServerPackage.Version.Version >= new Version(1, 11, 2, 0))
        {
            return;
        }

        // Run prerequisites installer (if it exists)
        var prerequisitesInstaller = PrerequisitesInstaller;
        var packagePath = Store.GetInstalledPath(ServerPackage.Id, ServerPackage.Version);
        var prerequisitesInstallerPath = Path.Combine(packagePath, prerequisitesInstaller);
        if (File.Exists(prerequisitesInstallerPath))
        {
            CurrentProcessStatus = Strings.ReportInstallingPrerequisites;
            var prerequisitesInstalled = false;
            while (!prerequisitesInstalled)
            {
                try
                {
                    var prerequisitesInstallerProcess = Process.Start(prerequisitesInstallerPath);
                    await prerequisitesInstallerProcess?.WaitForExitAsync();
                    prerequisitesInstalled = true;
                }
                catch
                {
                    // We'll enter this if UAC has been declined, but also if it timed out (which is a frequent case
                    // if you don't stay in front of your computer during the installation.
                    var result = await ServiceProvider.Get<IDialogService>().MessageBoxAsync("The installation of prerequisites has been canceled by user or failed to run. Do you want to run it again?", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                    if (result != MessageBoxResult.Yes)
                        break;
                }
            }
        }
    }

    /// <inheritdoc/>
    protected override string InstallErrorMessage => string.Format(Strings.ErrorInstallingVersion, ServerVersionFullName);

    /// <inheritdoc/>
    protected override string UninstallErrorMessage => string.Format(Strings.ErrorUninstallingVersion, FullName);

    /// <inheritdoc/>
    protected override Task UpdateVersionsFromStore(Action<int, int>? unusedPackagesProgress = null)
    {
        return Launcher.RetrieveAllStrideVersions(unusedPackagesProgress);
    }

    // Every Game Studio of the build, then the Stride packages of its version no other version uses, which the cleanup of
    // unused packages misses when nothing installed depends on them. Together: the running processes are checked once.
    /// <inheritdoc/>
    protected override Task UninstallLocalPackage(ProgressReport progressReport)
    {
        var version = LocalPackage!.Version;
        var used = StridePackageReferences.Find(Store, Store.GetPackagesInstalled(Store.MainPackageIds).Where(package => package.Version != version));
        return Store.UninstallPackages([.. Store.GetStridePackagesInstalled(version)
            .Where(package => !used.Contains(package))
            .OrderBy(package => !Store.MainPackageIds.Contains(package.Id))], null);
    }

    /// <inheritdoc/>
    protected override void UpdateStatus()
    {
        base.UpdateStatus();
        OnPropertyChanging(nameof(ServerVersionFullName), nameof(Label));
        OnPropertyChanged(nameof(ServerVersionFullName), nameof(Label));
    }

    /// <inheritdoc/>
    protected override void UpdateInstallStatus()
    {
        switch (CurrentProgressAction)
        {
            case ProgressAction.Download:
                CurrentProcessStatus = string.Format(Strings.ReportDownloadingVersion, ServerVersionFullName, CurrentProgress);
                break;
            case ProgressAction.Install:
                CurrentProcessStatus = string.Format(Strings.ReportInstallingVersion, ServerVersionFullName, CurrentProgress);
                break;
            case ProgressAction.Delete:
                CurrentProcessStatus = string.Format(Strings.ReportDeletingVersion, FullName, CurrentProgress);
                break;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Silently installs the companion Stride editor package at the same version (e.g.
    /// <c>Stride.GameStudio.Avalonia.Desktop</c> when the primary is <c>Stride.GameStudio</c>,
    /// or vice versa). If the companion package does not exist on the feed — which is the
    /// expected state once only one editor flavour is published — the failure is swallowed
    /// and the install continues normally.
    /// </remarks>
    protected override async Task TryInstallCompanionsAsync(PackageVersion version, ProgressReport progress)
    {
        var companionIds = new[] { GameStudioNames.StrideAvalonia, GameStudioNames.Stride }
            .Where(id => id != ServerPackage?.Id)
            // WPF (Stride.GameStudio) is Windows-only; skip on other platforms.
            .Where(id => OperatingSystem.IsWindows() || id != GameStudioNames.Stride);

        foreach (var companionId in companionIds)
        {
            // Skip if already installed at this version.
            if (Store.FindLocalPackage(companionId, version) is not null)
                continue;

            try
            {
                await Store.InstallPackage(companionId, version, [], progress);
            }
            catch
            {
                // Package not available on the feed for this version — skip silently.
            }
        }
    }

    /// <inheritdoc/>
    protected override void BeforeDownload()
    {
        base.BeforeDownload();
        // A nightly has no release notes: its changes are on GitHub (WhatsNewCommand)
        if (!IsNightly)
            ReleaseNotes.Show();
    }

    /// <inheritdoc/>
    protected override void AfterDownload()
    {
        base.AfterDownload();
        RunPrerequisitesInstaller().Forget();

        Launcher.ActiveVersion = this;
    }

    /// <summary>
    /// Fetches the documentation pages corresponding to this version from the server.
    /// </summary>
    internal async void FetchDocumentation()
    {
        var pages = await DocumentationPageViewModel.FetchGettingStartedPages(ServiceProvider, $"{Major}.{Minor}");
        await Dispatcher.InvokeAsync(() => { DocumentationPages.Clear(); DocumentationPages.AddRange(pages); });
    }

    internal void FetchReleaseNotes()
    {
        Dispatcher.Invoke(() =>
        {
            ReleaseNotes = new(Launcher, $"{Major}.{Minor}");
            ReleaseNotes.FetchReleaseNotes();
        });
    }
}
