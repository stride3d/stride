// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.IO.Pipes;
using Stride.Core.Assets;
using Stride.Core.CodeEditorSupport.VisualStudio;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Packages;
using Stride.Core.Presentation.Collections;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Presentation.Windows;
using Stride.DotNetEnvironment;
using Stride.Launcher.Assets.Localization;
using Stride.Launcher.Services;

namespace Stride.Launcher.ViewModels;

/// <summary>
/// This class represents the root view model of the launcher.
/// </summary>
public sealed class MainViewModel : DispatcherViewModel, IPackagesLogger, IDisposable
{
    private readonly NugetStore store;
    private readonly SortedObservableCollection<StrideVersionViewModel> strideVersions = [];
    private readonly UninstallHelper uninstallHelper;
    private readonly object objectLock = new();
    private readonly object unusedPackagesLock = new();
    private ObservableList<NewsPageViewModel> newsPages;
    private ReleaseNotesViewModel activeReleaseNotes;
    private StrideVersionViewModel? activeVersion;
    private bool isOffline;
    private bool isSynchronizing = true;
    private string? updateDownloadText;
    private string? updateDownloadSize;
    private int updateDownloadProgress;
    private bool isStartingStudio;
    private string currentToolTip;
    private readonly List<(DateTime Time, MessageLevel Level, string Message)> logMessages = [];
    private readonly ILauncherSettingsService _settings;
    private bool autoCloseLauncher;
    private int currentTab;
    private bool lastActiveVersionRestored;
    private AnnouncementViewModel announcement;
    private bool isVisible;
    private RuntimeChoice? selectedRuntime;

    internal ILauncherSettingsService Settings => _settings;

    public MainViewModel(IViewModelServiceProvider serviceProvider)
        : base(serviceProvider)
    {
        _settings = serviceProvider.Get<ILauncherSettingsService>();
        autoCloseLauncher = _settings.CloseLauncherAutomatically;
        currentTab = _settings.CurrentTab;
        UpdateRuntimes();
        DependentProperties.Add("ActiveVersion", ["ActiveDocumentationPages"]);
        store = Launcher.InitializeNugetStore();
        store.Logger = this;

        DisplayReleaseAnnouncement();

        VsixPackage2019 = new(this, store, store.VsixPackageId, NugetStore.VsixSupportedVsVersion.VS2019);
        VsixPackage2022 = new(this, store, store.VsixPackageId, NugetStore.VsixSupportedVsVersion.VS2022AndNext);
        // Commands
        InstallLatestVersionCommand = new AnonymousTaskCommand(ServiceProvider, InstallLatestVersion) { IsEnabled = false };
        OpenUrlCommand = new AnonymousTaskCommand<string>(ServiceProvider, OpenUrl);
        ReconnectCommand = new AnonymousTaskCommand(ServiceProvider, async () =>
        {
            // We are back online (or so we think)
            IsOffline = false;
            await FetchOnlineData();
        });
        RefreshCommand = new AnonymousTaskCommand(ServiceProvider, RefreshVersions);
        StartStudioCommand = new AnonymousTaskCommand(ServiceProvider, StartStudio) { IsEnabled = false };

        foreach (var devVersion in _settings.DeveloperVersions)
        {
            var version = new StrideDevVersionViewModel(this, store, [(null, devVersion)], false);
            strideVersions.Add(version);
        }
        FetchOnlineData().Forget();
        LoadRecentProjects();
        uninstallHelper = new(serviceProvider, store);
        GameStudioSettings.RecentProjectsUpdated += (sender, e) => Dispatcher.InvokeAsync(LoadRecentProjects).Forget();
        // The release notes keep the images of the theme shown: from the launcher's setting, or the system's
        if (Avalonia.Application.Current is { } application)
            application.ActualThemeVariantChanged += (sender, e) => activeReleaseNotes?.ApplyTheme();
    }

    /// <summary>Test-only constructor. Skips NuGet, network, and file-system initialisation.</summary>
    internal MainViewModel(IViewModelServiceProvider serviceProvider, ILauncherSettingsService settings)
        : base(serviceProvider)
    {
        _settings = settings;
        autoCloseLauncher = settings.CloseLauncherAutomatically;
        currentTab = settings.CurrentTab;
        newsPages = [];
        currentToolTip = string.Empty;
        activeReleaseNotes = null!;
        store = null!;
        uninstallHelper = null!;
    }

    public void Dispose()
    {
        uninstallHelper.Dispose();
    }

    public static IntPtr WindowHandle { get; set; }

    /// <summary>
    /// Raised when the launcher should close itself — e.g. because Game Studio signalled back
    /// via the cross-platform pipe IPC (Linux) or a Win32 WM_CLOSE (Windows).
    /// </summary>
    internal event EventHandler? CloseRequested;

    public IEnumerable<StrideVersionViewModel> StrideVersions => strideVersions;

    public VsixVersionViewModel VsixPackage2019 { get; }

    public VsixVersionViewModel VsixPackage2022 { get; }

    /// <summary>
    /// Gets whether <see cref="ActiveVersion"/> is being changed, while the controls bound to it update.
    /// </summary>
    internal bool IsSwitchingVersion { get; private set; }

    public StrideVersionViewModel? ActiveVersion
    {
        get { return activeVersion; }
        set
        {
            var previous = activeVersion;
            bool changed;
            // The Game Studio selector sets the editor while it changes version: not a choice of the user
            IsSwitchingVersion = true;
            try
            {
                changed = SetValue(ref activeVersion, value);
            }
            finally
            {
                IsSwitchingVersion = false;
            }
            if (changed)
            {
                previous?.IsActive = false;
                value?.IsActive = true;
                // The editor the user last picked, when this version has it; shown again in the selector, which may have
                // lost its selection with its items
                value?.UpdateSelectedEditor();
                Dispatcher.InvokeAsync(() => StartStudioCommand.IsEnabled = value?.CanStart ?? false);
                RefreshRuntimes();
                // A click on a recent project opens it with the active version when several local builds match it
                UpdateRecentProjectsOpenOptions();
            }
        }
    }

    private void UpdateRecentProjectsOpenOptions()
    {
        List<RecentProjectViewModel> projects;
        lock (RecentProjects)
        {
            projects = [.. RecentProjects];
        }
        Dispatcher.InvokeAsync(() =>
        {
            foreach (var project in projects)
                project.UpdateOpenOptions(StrideVersions);
        });
    }

    public ObservableList<RecentProjectViewModel> RecentProjects { get; } = [];

    public ObservableList<NewsPageViewModel> NewsPages { get { return newsPages; } private set { SetValue(ref newsPages, value); } }

    public ReleaseNotesViewModel ActiveReleaseNotes
    {
        get { return activeReleaseNotes; }
        set
        {
            // Only the shown release notes follow theme changes: the others catch up when they are shown
            value?.ApplyTheme();
            SetValue(ref activeReleaseNotes, value);
        }
    }

    public ObservableList<DocumentationPageViewModel> ActiveDocumentationPages => ActiveVersion.Yield().Concat(StrideVersions).OfType<StrideStoreVersionViewModel>().FirstOrDefault()?.DocumentationPages;

    public AnnouncementViewModel Announcement
    {
        get { return announcement; }
        set
        {
            var previous = announcement;
            if (SetValue(ref announcement, value))
            {
                if (previous is not null)
                    previous.PropertyChanged -= OnAnnouncementValidated;
                if (value is not null)
                    value.PropertyChanged += OnAnnouncementValidated;
            }
        }
    }

    private void OnAnnouncementValidated(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AnnouncementViewModel.Validated) && announcement?.Validated == true)
            Announcement = null;
    }

    public bool IsOffline { get { return isOffline; } set { SetValue(ref isOffline, value); } }

    public bool IsSynchronizing { get { return isSynchronizing; } set { SetValue(ref isSynchronizing, value); } }

    /// <summary>
    /// Gets what the window shows while an update of the launcher downloads, or null. The window takes no input meanwhile:
    /// the launcher closes for the update right after.
    /// </summary>
    public string? UpdateDownloadText { get { return updateDownloadText; } private set { SetValue(ref updateDownloadText, value); } }

    /// <summary>Gets the size of that download so far, with its total when known, such as "12.7 / 21.4 MB".</summary>
    public string? UpdateDownloadSize { get { return updateDownloadSize; } private set { SetValue(ref updateDownloadSize, value); } }

    /// <summary>Gets how far that download is, in percent; -1 while its size is unknown.</summary>
    public int UpdateDownloadProgress { get { return updateDownloadProgress; } private set { SetValue(ref updateDownloadProgress, value); } }

    /// <summary>
    /// Gets whether Game Studio is being started (the recent projects can't start another one meanwhile).
    /// </summary>
    public bool IsStartingStudio { get { return isStartingStudio; } private set { SetValue(ref isStartingStudio, value); } }

    public string CurrentToolTip { get { return currentToolTip; } set { SetValue(ref currentToolTip, value); } }

    public string LogMessages
    {
        get
        {
            lock (logMessages)
            {
                if (logMessages.Count == 0)
                    return "Empty";
                return string.Join(Environment.NewLine, logMessages.Select(x => $"[{x.Time:HH:mm:ss}] {x.Level}: {x.Message}"));
            }
        }
    }

    public bool AutoCloseLauncher { get { return autoCloseLauncher; } set { SetValue(ref autoCloseLauncher, value, () => { _settings.CloseLauncherAutomatically = value; _settings.Save(); }); } }

    // Applies from the next start: an update check now could run alongside the one from startup
    public bool IncludePrereleaseUpdates
    {
        get => _settings.IncludePrereleaseUpdates;
        set => SetValue(_settings.IncludePrereleaseUpdates != value, () => { _settings.IncludePrereleaseUpdates = value; _settings.Save(); });
    }

    /// <summary>
    /// Gets or sets whether the nightly builds are listed: whether the user's NuGet.config has the nightly feed, as
    /// <c>dotnet nuget add source</c> would add it. The version list follows right away.
    /// </summary>
    public bool ShowNightlyBuilds
    {
        get => store?.HasPackageSource(NugetStore.NightlyFeedUrl) ?? false;
        set
        {
            if (store is null || value == ShowNightlyBuilds)
                return;
            SetNightlyFeed(value).Forget();
        }
    }

    private async Task SetNightlyFeed(bool enabled)
    {
        // Turning them on asks every time: it's rare, and the moment to read what nightlies are
        if (enabled && await ServiceProvider.Get<IDialogService>().MessageBoxAsync(Strings.AskShowNightlyBuilds, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            // The check box shows the feed again
            OnPropertyChanged(nameof(ShowNightlyBuilds));
            return;
        }
        try
        {
            await RunLockTask(() =>
            {
                store.SetPackageSource(NugetStore.NightlyFeedName, NugetStore.NightlyFeedUrl, enabled);
                return true;
            });
        }
        catch (Exception e)
        {
            // A NuGet.config that can't be written: the check box shows the feed as it is
            OnPropertyChanged(nameof(ShowNightlyBuilds));
            await ServiceProvider.Get<IDialogService>().MessageBoxAsync(string.Format(Strings.ErrorChangingNuGetConfig, e.Message), MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        OnPropertyChanged(nameof(ShowNightlyBuilds));
        // The server listing only adds and updates rows: the rows of nightlies that aren't installed go first
        await Dispatcher.InvokeAsync(() => strideVersions.RemoveWhere(x => x is StrideStoreVersionViewModel { IsNightly: true, CanDelete: false }));
        await RetrieveServerStrideVersions();
    }

    public IReadOnlyList<ThemeVariantChoice> ThemeVariantChoices { get; } =
        [new("Dark", Strings.ThemeVariantDark), new("Light", Strings.ThemeVariantLight), new("System", Strings.ThemeVariantSystem)];

    // Applies right away, through App directly: no service for this one call (in tests, there's no App and it does nothing)
    public ThemeVariantChoice SelectedThemeVariant
    {
        get => ThemeVariantChoices.FirstOrDefault(x => string.Equals(x.Value, _settings.ThemeVariant, StringComparison.OrdinalIgnoreCase)) ?? ThemeVariantChoices[0];
        set => SetValue(value is not null && value != SelectedThemeVariant, () => { _settings.ThemeVariant = value.Value; _settings.Save(); App.ApplyThemeVariant(value.Value); });
    }

    public string PreferredEditor
    {
        get => _settings.PreferredEditor;
        set
        {
            if (_settings.PreferredEditor != value)
            {
                _settings.PreferredEditor = value;
                _settings.Save();
            }
        }
    }

    public int CurrentTab
    {
        get => currentTab;
        set
        {
            if (SetValue(ref currentTab, value))
            {
                _settings.CurrentTab = value;
                _settings.Save();
            }
        }
    }

    /// <summary>A .NET major Game Studio can be started on; a null major means the one the project needs.</summary>
    public sealed record RuntimeChoice(int? Major, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>The automatic choice, then every installed .NET major the editor could run on.</summary>
    public ObservableList<RuntimeChoice> AvailableRuntimes { get; } = [];

    public RuntimeChoice? SelectedRuntime
    {
        get => selectedRuntime;
        set
        {
            // Null only comes from the binding while the list is rebuilt; the preference stays.
            if (value is not null && SetValue(ref selectedRuntime, value))
            {
                _settings.PreferredRuntime = value.Major?.ToString() ?? "";
                _settings.Save();
            }
        }
    }

    /// <summary>Recomputes the runtime choices for the active version, on the UI thread.</summary>
    public void RefreshRuntimes() => Dispatcher.InvokeAsync(UpdateRuntimes);

    // The editor's own .NET major as the default (no explicit choice), then each major above it with both the runtime and
    // the SDK installed. Every entry is a minimum: the project raises it when it needs a newer major. Only the default for
    // an editor that doesn't take a runtime choice, which hides the selector.
    private void UpdateRuntimes()
    {
        AvailableRuntimes.Clear();
        string? appDll = null;
        try
        {
            appDll = ActiveVersion?.LocateMainExecutable() is { } executable ? Path.ChangeExtension(executable, ".dll") : null;
        }
        catch (InvalidOperationException)
        {
            // No editor found for this version: only the default.
        }
        var newer = new List<RuntimeChoice>();
        var defaultLabel = Strings.RuntimeDefault;
        if (appDll is not null && File.Exists(appDll) && DotNetHostSelector.SupportsHostSelection(appDll))
        {
            var install = DotNetInstall.Detect();
            var native = DotNetHostSelector.ReadNativeMajor(appDll);
            if (native > 0)
                defaultLabel = string.Format(Strings.RuntimeDefaultMajor, native);
            foreach (var major in install?.Majors().Where(m => m > native && install.HasSdk(m)) ?? [])
                newer.Add(new RuntimeChoice(major, string.Format(Strings.RuntimeNewerMajor, major)));
        }
        AvailableRuntimes.Add(new RuntimeChoice(null, defaultLabel));
        foreach (var choice in newer)
            AvailableRuntimes.Add(choice);
        // The preference is kept as it is when the list can't offer it. The ComboBox lost its selection with the
        // old items, so the change is raised even when the same choice comes back.
        selectedRuntime = null;
        SetValue(ref selectedRuntime, AvailableRuntimes.FirstOrDefault(r => r.Major?.ToString() == _settings.PreferredRuntime) ?? AvailableRuntimes[0], nameof(SelectedRuntime));
    }

    /// <summary>
    /// Gets or Sets the visibility status of this instance.
    /// </summary>
    public bool IsVisible { get { return isVisible; } set { SetValue(ref isVisible, value); } }

    public CommandBase InstallLatestVersionCommand { get; }

    public CommandBase OpenUrlCommand { get; }

    public CommandBase ReconnectCommand { get; }

    /// <summary>
    /// Gets the command that lists the versions again, installed and on the feeds: a release published since the start
    /// shows without a restart.
    /// </summary>
    public CommandBase RefreshCommand { get; }

    public CommandBase StartStudioCommand { get; }

    private async Task FetchOnlineData()
    {
        // We ensure that the self-updater task starts once the app is running because it might invoke dialogs.
        IsSynchronizing = true;
        await Task.Run(async () =>
        {
            await ListLocalStrideVersions();
            // Only records which packages the installed versions use (nothing is unused yet), for the cleanup after a
            // later uninstall or update. It reads every installed package: in the background, the list is shown already.
            var usedPackagesTask = Task.Run(() => CleanUpUnusedPackages(null));
            await RunLockTask(async () =>
            {
                try
                {
                    await SelfUpdater.SelfUpdate(ServiceProvider, store, _settings.IncludePrereleaseUpdates, (text, size, progress) => Dispatcher.InvokeAsync(() =>
                    {
                        UpdateDownloadText = text;
                        UpdateDownloadSize = size;
                        UpdateDownloadProgress = progress;
                    }).Forget());
                }
                catch (Exception e)
                {
                    var message = $@"**An error occurred while updating the launcher. If the problem persists, please reinstall this application.**
### Log
```
{LogMessages}
```

### Exception
```
{e.FormatSummary(false).TrimEnd(Environment.NewLine.ToCharArray())}
```";
                    await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.OK, MessageBoxImage.Error);
                    // We do not want our users to use the old launcher when a new one is available.
                    if (e is not HttpRequestException) // Prevent launcher closing when the user does not have internet access
                        Environment.Exit(1);
                }
            });
            // Run news task early so that it can run while we fetch package versions
            var newsTask = FetchNewsPages();

            await RetrieveServerStrideVersions();
            await VsixPackage2019.UpdateFromStore();
            await VsixPackage2022.UpdateFromStore();
            await CheckForFirstInstall();

            await usedPackagesTask;
            await newsTask;
        });
        IsSynchronizing = false;
    }

    internal void LoadRecentProjects()
    {
        lock (RecentProjects)
        {
            RecentProjects.Clear();
            foreach (var mruFile in GameStudioSettings.GetMostRecentlyUsed())
            {
                RecentProjects.Add(new(this, mruFile));
            }
        }
    }

    /// <param name="unusedPackagesProgress">Called before each unused package is removed, with the count removed so far and the total.</param>
    // The versions part of the startup: no launcher update check, news or first install, and no cleanup of unused
    // packages (it follows an uninstall). A refresh while offline tries the feeds again, as Reconnect does
    private async Task RefreshVersions()
    {
        if (IsSynchronizing)
            return;
        IsOffline = false;
        IsSynchronizing = true;
        try
        {
            await Task.Run(async () =>
            {
                await ListLocalStrideVersions();
                await RetrieveServerStrideVersions();
                await VsixPackage2019.UpdateFromStore();
                await VsixPackage2022.UpdateFromStore();
            });
        }
        finally
        {
            IsSynchronizing = false;
        }
    }

    public async Task RetrieveAllStrideVersions(Action<int, int>? unusedPackagesProgress = null)
    {
        Dispatcher.Invoke(() => IsSynchronizing = true);
        await RetrieveLocalStrideVersions(unusedPackagesProgress);
        await RetrieveServerStrideVersions();
        Dispatcher.Invoke(() => IsSynchronizing = false);
    }

    private HashSet<NugetLocalPackage> referencedPackages = new(StridePackageReferences.Comparer);

    private async Task RemoveUnusedPackages(IEnumerable<NugetLocalPackage> mainPackages, Action<int, int>? progress)
    {
        var previousReferencedPackages = referencedPackages;
        referencedPackages = StridePackageReferences.Find(store, mainPackages);
        var unusedPackages = StridePackageReferences.FindUnused(store, previousReferencedPackages, referencedPackages);
        if (unusedPackages.Count == 0)
            return;

        try
        {
            // Together: the running processes are checked once for all of them
            await store.UninstallPackages(unusedPackages, progress);
        }
        catch (OperationCanceledException)
        {
            // Kept by the user (still in use): nothing was removed, they are checked again on the next pass.
            referencedPackages.UnionWith(unusedPackages);
        }
    }

    /// <summary>
    /// Updates the list with the installed versions, then removes the packages no installed version uses anymore.
    /// </summary>
    /// <param name="unusedPackagesProgress">Called before each unused package is removed, with the count removed so far and the total.</param>
    public async Task RetrieveLocalStrideVersions(Action<int, int>? unusedPackagesProgress = null)
    {
        await ListLocalStrideVersions();
        await CleanUpUnusedPackages(unusedPackagesProgress);
    }

    // Removes the Stride packages that the installed versions used at the previous call and don't use anymore: after
    // an uninstall or an update. The first call only records which ones they use.
    private async Task CleanUpUnusedPackages(Action<int, int>? progress)
    {
        try
        {
            // Its own lock: a cleanup runs one at a time, without holding up the list updates for its seconds of reading.
            // The installed versions are read in it: read before, a version uninstalled meanwhile would still count as installed.
            await Task.Run(() =>
            {
                lock (unusedPackagesLock)
                {
                    List<NugetLocalPackage> localPackages;
                    lock (objectLock)
                    {
                        localPackages = store.GetPackagesInstalled(store.MainPackageIds).FilterStrideMainPackages().ToList();
                    }
                    Task.WaitAll(RemoveUnusedPackages(localPackages, progress));
                }
            });
        }
        catch (Exception e)
        {
            var message = $@"**Failed to remove unused NuGet package(s).**

### Exception
```
{e.FormatSummary(false).TrimEnd(Environment.NewLine.ToCharArray())}
```";
            await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task ListLocalStrideVersions()
    {
        List<RecentProjectViewModel> currentRecentProjects;
        lock (RecentProjects)
        {
            currentRecentProjects = new(RecentProjects);
        }
        try
        {
            var localPackages = await RunLockTask(() => store.GetPackagesInstalled(store.MainPackageIds).FilterStrideMainPackages().OrderByDescending(p => p.Version).ToList());
            lock (objectLock)
            {
                // Retrieve all local packages
                // One row per major.minor, one for its nightlies, and one per tag of custom builds
                var packages = localPackages.Where(p => !store.IsDevRedirectPackage(p)).GroupBy(p => (p.Version.Version.Major, p.Version.Version.Minor, Channel: StrideVersionViewModel.ChannelOf(p.Version)), p => p);
                var updatedLocalPackages = new HashSet<StrideStoreVersionViewModel>();
                foreach (var package in packages)
                {
                    var localPackage = package.FirstOrDefault();
                    if (localPackage is not null)
                    {
                        // Find if we already have this package in our list
                        int index = strideVersions.BinarySearch(package.Key);
                        StrideStoreVersionViewModel version;
                        if (index < 0)
                        {
                            // If not, add it
                            version = new(this, store, localPackage, localPackage.Id, package.Key.Major, package.Key.Minor, package.Key.Channel);
                            Dispatcher.Invoke(() => strideVersions.Add(version));
                        }
                        else
                        {
                            version = (StrideStoreVersionViewModel)strideVersions[index];
                        }
                        version.UpdateLocalPackage(localPackage, package);
                        updatedLocalPackages.Add(version);
                    }
                }

                // Update versions that are not installed locally anymore
                Dispatcher.Invoke(() =>
                {
                    foreach (var strideUninstalledVersion in strideVersions.OfType<StrideStoreVersionViewModel>().Where(x => !updatedLocalPackages.Contains(x)))
                        strideUninstalledVersion.UpdateLocalPackage(null, Array.Empty<NugetLocalPackage>());
                });
            }

            // Updated in place: the local builds are the top rows, and removing them all to add them back scrolled the
            // list to the top. A new one is made here, off the UI thread: it reads the disk.
            var existingDevVersions = await Dispatcher.InvokeAsync(() => strideVersions.OfType<StrideDevVersionViewModel>().ToList());
            var keptDevVersions = new HashSet<StrideDevVersionViewModel>();
            var newDevVersions = new List<StrideDevVersionViewModel>();
            // One row per checkout, its -devN suffix: one folder builds one version. A stub only points to the checkout's
            // project, so the stubs of the versions it had before start its current build under an old name; the packages of
            // the versions it had before are older states of it. Those are hidden, and removed with the row.
            // A checkout builds the WPF and the Avalonia Game Studio, two packages of the same version: one row, as a release,
            // whose Game Studio is picked under Start. The WPF one first, which names the row
            foreach (var checkout in localPackages.Where(store.IsDevRedirectPackage).GroupBy(x => x.Version.LocalBuildTag ?? x.Version.ToString()))
            {
                try
                {
                    var built = checkout.Select(x => StrideDevVersionViewModel.CheckoutBuildVersion(x.Path, x.Id)).FirstOrDefault(x => x is not null);
                    var version = StrideDevVersionViewModel.ChooseCheckoutVersion(checkout.Select(x => (x.Version, NugetStore.TryGetDevRedirectProjectDirectory(x.Path, x.Id) is not null)), built);
                    List<(NugetLocalPackage? Package, UDirectory Path)> builds = [.. checkout.Where(x => x.Version == version).OrderBy(x => x.Id, StringComparer.Ordinal)
                        .Select(x => ((NugetLocalPackage?)x, new UDirectory(store.GetRealPath(x))))];
                    List<NugetLocalPackage> olderPackages = [.. checkout.Where(x => x.Version != version).OrderBy(x => x.Id, StringComparer.Ordinal).ThenBy(x => x.Version)];
                    var builtVersion = built != version ? built : null;
                    if (existingDevVersions.FirstOrDefault(x => x.Matches(builds, olderPackages, builtVersion)) is { } existing)
                        keptDevVersions.Add(existing);
                    else
                        newDevVersions.Add(new StrideDevVersionViewModel(this, store, builds, true, olderPackages, builtVersion));
                }
                catch (Exception e)
                {
                    await ServiceProvider.Get<IDialogService>().MessageBoxAsync(string.Format(Strings.ErrorDevRedirect, e), MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            await Dispatcher.InvokeAsync(() =>
            {
                strideVersions.RemoveWhere(x => x is StrideDevVersionViewModel devVersion && !keptDevVersions.Contains(devVersion));
                foreach (var devVersion in newDevVersions)
                    strideVersions.Add(devVersion);
            });
        }
        catch (Exception e)
        {
            // TODO: error
            e.Ignore();
        }
        finally
        {
            UpdateActiveVersion();
            await Dispatcher.InvokeAsync(() =>
            {
                foreach (var project in currentRecentProjects)
                    project.UpdateOpenOptions(StrideVersions);
                UpdateWhatsNewToolTips();
            });
        }
    }

    // The What's new tooltip of a nightly row names the build it starts from, which can be in another row
    private void UpdateWhatsNewToolTips()
    {
        foreach (var version in StrideVersions.OfType<StrideStoreVersionViewModel>().Where(x => x.IsNightly))
            version.UpdateWhatsNewToolTip();
    }

    // Once the local builds are listed too: they can be the active version, or the only installed ones
    private void UpdateActiveVersion()
    {
        lock (objectLock)
        {
            // When it is now invalid: an installed release first, then a local build (the top rows, for their developer)
            if (ActiveVersion is null || !strideVersions.Contains(ActiveVersion) || !ActiveVersion.CanDelete)
                ActiveVersion = StrideVersions.OfType<StrideStoreVersionViewModel>().FirstOrDefault(x => x.CanDelete && x.IsReleaseChannel) ?? StrideVersions.FirstOrDefault(x => x.CanDelete);

            if (!lastActiveVersionRestored)
            {
                var restoredVersion = StrideVersions.FirstOrDefault(x => x.CanDelete && x.Name == _settings.ActiveVersion);
                if (restoredVersion is not null)
                {
                    ActiveVersion = restoredVersion;
                    lastActiveVersionRestored = true;
                }
            }
        }
    }

    private async Task RetrieveServerStrideVersions()
    {
        try
        {
            var serverPackages = await RunLockTask(() => store
                .FindSourcePackages(store.MainPackageIds, CancellationToken.None).Result
                .FilterStrideMainPackages()
                .Where(p => !store.IsDevRedirectPackage(p))
                .OrderByDescending(p => p.Version)
                .ToList());

            // Check if we could connect to the server
            var wasOffline = IsOffline;
            IsOffline = serverPackages.Count == 0;

            // Inform the user if we just switched offline
            if (IsOffline && !wasOffline)
            {
                var message =
                    $"""
                    **{Strings.ErrorOfflineMode}**
                    ### Log
                    ```
                    {LogMessages}
                    ```
                    """;
                await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.OK, MessageBoxImage.Information);
            }

            // We are offline, let's stop here
            if (IsOffline)
                return;

            lock (objectLock)
            {
                // Retrieve all server packages (ignoring dev ones)
                // One row per major.minor, one for its nightlies, and one per tag of custom builds
                var packages = serverPackages
                    //.Where(x => !string.Equals(x.Source, Environment.ExpandEnvironmentVariables(store.DevSource), StringComparison.OrdinalIgnoreCase))
                    .GroupBy(p => (p.Version.Version.Major, p.Version.Version.Minor, Channel: StrideVersionViewModel.ChannelOf(p.Version)), p => p);
                foreach (var package in packages)
                {
                    var serverPackage = package.FirstOrDefault();
                    if (serverPackage is not null)
                    {
                        // Find if we already have this package in our list
                        int index = strideVersions.BinarySearch(package.Key);
                        StrideStoreVersionViewModel version;
                        if (index < 0)
                        {
                            // If not, add it
                            version = new(this, store, null, serverPackage.Id, package.Key.Major, package.Key.Minor, package.Key.Channel);
                            Dispatcher.Invoke(() => strideVersions.Add(version));
                        }
                        else
                        {
                            // If yes, update it and remove it from the list of old version
                            version = (StrideStoreVersionViewModel)strideVersions[index];
                        }
                        version.UpdateServerPackages([.. package]);
                    }
                }
            }
        }
        catch (Exception e)
        {
            // TODO: error
            e.Ignore();
        }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                // Allow to install the latest version if any version is found
                var latestVersion = LatestLine();
                if (latestVersion is not null)
                {
                    // Latest version not installed and can be downloaded
                    if (latestVersion.CanBeDownloaded)
                        InstallLatestVersionCommand.IsEnabled = latestVersion is { CanDelete: false, CanBeDownloaded: true };
                }

                OnPropertyChanging(nameof(ActiveDocumentationPages));
                OnPropertyChanged(nameof(ActiveDocumentationPages));
                UpdateWhatsNewToolTips();
            });
        }
    }

    public async Task CheckForFirstInstall()
    {
        const string prerequisitesRunTaskName = "PrerequisitesRun";

        if (!HasDoneTask(prerequisitesRunTaskName))
        {
            foreach (var version in StrideVersions.OfType<StrideStoreVersionViewModel>().Where(x => x.CanDelete))
            {
                await version.RunPrerequisitesInstaller();
            }
            SaveTaskAsDone(prerequisitesRunTaskName);
        }

        bool firstInstall = StrideVersions.All(x => !x.CanDelete) && StrideVersions.Any(x => x.CanBeDownloaded && x.IsReleaseChannel);

        await Dispatcher.InvokeTask(async () =>
        {
            if (firstInstall)
            {
                var result = await ServiceProvider.Get<IDialogService>().MessageBoxAsync(Strings.AskInstallVersion, MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (result == MessageBoxResult.Yes)
                {
                    var versionToInstall = StrideVersions.First(x => x.CanBeDownloaded && x.IsReleaseChannel);
                    await versionToInstall.Download(true);

                    // if VS2022+ is installed (version 17.x+)
                    if (VsixPackage2022 is { IsLatestVersionInstalled: false, CanBeDownloaded: true } && VisualStudioVersions.AvailableInstances.Any(ide => ide.InstallationVersion.Major >= 17))
                    {
                        result = await ServiceProvider.Get<IDialogService>().MessageBoxAsync(string.Format(Strings.AskInstallVSIX, "2022"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (result == MessageBoxResult.Yes)
                        {
                            await VsixPackage2022.ExecuteAction();
                        }
                    }

                    // if VS2019 is installed (version 16.x)
                    if (VsixPackage2019 is { IsLatestVersionInstalled: false, CanBeDownloaded: true } && VisualStudioVersions.AvailableInstances.Any(ide => ide.InstallationVersion.Major == 16))
                    {
                        result = await ServiceProvider.Get<IDialogService>().MessageBoxAsync(string.Format(Strings.AskInstallVSIX, "2019"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (result == MessageBoxResult.Yes)
                        {
                            await VsixPackage2019.ExecuteAction();
                        }
                    }
                }
            }
        });
    }

    /// <summary>
    /// Execute action <paramref name="action"/> under the exclusive lock <see cref="objectLock"/>.
    /// </summary>
    /// <typeparam name="T">Return type of action.</typeparam>
    /// <param name="action">Action to be executed.</param>
    /// <returns>Result of executing <paramref name="action"/>.</returns>
    internal Task<T> RunLockTask<T>(Func<T> action)
    {
        return Task.Run(() =>
        {
            lock (objectLock)
            {
                return action();
            }
        });
    }

    public Task StartStudio()
    {
        return StartStudio(null);
    }

    /// <summary>Starts the active version's editor, on <paramref name="sessionPath"/> when given.</summary>
    public async Task StartStudio(string? sessionPath)
    {
        if (ActiveVersion is null)
            return;

        var args = new List<string>();

        if (AutoCloseLauncher)
        {
            if (OperatingSystem.IsWindows())
            {
                // WindowHandle is a Win32 HWND populated by MainWindow.OnOpened on Windows only.
                args.AddRange(["/LauncherWindowHandle", WindowHandle.ToString()]);
            }
            else
            {
                // On Linux (and other non-Windows platforms) the Avalonia GameStudio uses a named
                // pipe to signal the launcher that it has started. The launcher listens on the pipe
                // and raises CloseRequested when a connection arrives.
                var pipeName = $"stride-launcher-{Environment.ProcessId}";
                _ = WaitForGameStudioPipeSignalAsync(pipeName);
                args.AddRange(["/LauncherPipe", pipeName]);
            }
        }

        try
        {
            Dispatcher.Invoke(() =>
            {
                StartStudioCommand.IsEnabled = false;
                IsStartingStudio = true;
            });
            var mainExecutable = ActiveVersion.LocateMainExecutable();

            var appDll = Path.ChangeExtension(mainExecutable, ".dll");
            if (sessionPath is not null)
                args.Add(sessionPath);

            // An explicit .NET major re-executes the editor through the muxer on it (see DotNetHostSelector), for an
            // editor that understands the option; an older one would take it for a session path.
            ProcessStartInfo? startInfo;
            if (SelectedRuntime?.Major is { } runtimeMajor && DotNetHostSelector.SupportsHostSelection(appDll))
            {
                args.AddRange([DotNetHostSelector.FrameworkArg, $"net{runtimeMajor}.0"]);
                // The re-executed editor doesn't decide again: the session and the SDK it will use (that of the session's folder,
                // else of the folder it starts in, below) count here
                var decision = DotNetHostSelector.ResolveFor(appDll, DotNetHostSelector.ReadNativeMajor(appDll), sessionPath, args, Path.GetDirectoryName(mainExecutable));
                if (decision.Kind == DotNetHostSelector.DecisionKind.Missing)
                {
                    await ServiceProvider.Get<IDialogService>().MessageBoxAsync(decision.Reason!, MessageBoxButton.OK, MessageBoxImage.Error);
                    startInfo = null;
                }
                else
                {
                    startInfo = decision.Kind == DotNetHostSelector.DecisionKind.Relaunch
                        ? DotNetHostSelector.RelaunchStartInfo(appDll, decision.Major, args, decision.Install)
                        : await NativeStartInfoAsync(appDll, args);
                }
            }
            else
            {
                startInfo = await NativeStartInfoAsync(appDll, args);
            }

            if (startInfo is not null)
            {
                // We set the WorkingDirectory so that global.json is properly resolved
                startInfo.WorkingDirectory = Path.GetDirectoryName(mainExecutable);
                // dotnet.exe is a console program; started from the launcher it would get a console window of its own.
                startInfo.CreateNoWindow = true;
                // On macOS, in the bundle that Game Studio writes, else it starts there itself
                if (!OperatingSystem.IsMacOS() || !await Task.Run(() => MacBundleStart.StartGameStudio(startInfo, ToolUpdater.Log.Write)))
                    Process.Start(startInfo);
            }
        }
        catch (Exception e)
        {
            var message = string.Format(Strings.ErrorStartingProcess, e.FormatSummary(true));
            await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await Task.Delay(5000);
        await Dispatcher.InvokeAsync(() =>
        {
            StartStudioCommand.IsEnabled = ActiveVersion is not null && ActiveVersion.CanStart;
            IsStartingStudio = false;
            //Save settings because launcher maybe have not been closed
            _settings.ActiveVersion = ActiveVersion is not null ? ActiveVersion.Name : "";
            _settings.Save();
        });
    }

    // Null when the editor's .NET is missing and was not installed.
    private async Task<ProcessStartInfo?> NativeStartInfoAsync(string appDll, IReadOnlyList<string> args)
        => await EditorDotNet.EnsureAsync(ServiceProvider.Get<IDialogService>(), appDll) ? DotNetHostSelector.NativeStartInfo(appDll, args) : null;

    /// <summary>
    /// Waits for Game Studio to connect to the named pipe and signal that it has started,
    /// then raises <see cref="CloseRequested"/> so that the launcher window closes gracefully.
    /// Used on Linux (and other non-Windows platforms) as an alternative to the Win32
    /// <c>/LauncherWindowHandle</c> IPC mechanism.
    /// </summary>
    private async Task WaitForGameStudioPipeSignalAsync(string pipeName)
    {
        try
        {
            using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            // Wait up to 2 minutes for Game Studio to start and connect
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await server.WaitForConnectionAsync(cts.Token);
            // Game Studio connected — ask the window to close gracefully
            await Dispatcher.InvokeAsync(() => CloseRequested?.Invoke(this, EventArgs.Empty));
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    // The row "install the latest version" installs: the newest line with a release, rather than one that only has betas
    // or local builds of the dev feed yet (the checkouts are the top rows, the nightlies and the custom builds have rows
    // of their own)
    private StrideStoreVersionViewModel? LatestLine()
    {
        var lines = strideVersions.OfType<StrideStoreVersionViewModel>().Where(x => x.IsReleaseChannel).ToList();
        return lines.FirstOrDefault(x => x.AlternateVersions.Any(build => StrideVersionViewModel.IsReleaseVersion(build.Version))) ?? lines.FirstOrDefault();
    }

    private async Task InstallLatestVersion()
    {
        var latestVersion = LatestLine();
        // Should never happen
        if (latestVersion is null || !latestVersion.CanBeDownloaded)
            return;

        if (latestVersion.IsProcessing)
        {
            await ServiceProvider.Get<IDialogService>().MessageBoxAsync(Strings.InstallAlreadyInProgress, MessageBoxButton.OK, MessageBoxImage.Information);
            InstallLatestVersionCommand.IsEnabled = false;
            return;
        }

        latestVersion.DownloadCommand.Execute();
    }

    private async Task OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        // FIXME: catch only specific exceptions?
        catch (Exception)
        {
            await ServiceProvider.Get<IDialogService>().MessageBoxAsync(Strings.ErrorOpeningBrowser, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task FetchNewsPages()
    {
        var pages = await NewsPageViewModel.FetchNewsPages(ServiceProvider, 30);
        var sortedPages = pages.OrderBy(x => x.Date).Reverse().ToList();
        Dispatcher.Invoke(() => NewsPages = new(sortedPages));
    }

    public bool HasDoneTask(string taskName) => _settings.IsTaskCompleted(taskName);

    public void SaveTaskAsDone(string taskName) => _settings.MarkTaskCompleted(taskName);

    private const int KeepOpenResult = 0;
    private const int CloseAnywayResult = 1;

    /// <summary>
    /// Determines whether the launcher can close right now, prompting the user to confirm
    /// if any Stride version is currently being downloaded or installed, and persists
    /// settings before returning <c>true</c>.
    /// </summary>
    /// <returns><c>true</c> if the caller should proceed with closing the window; <c>false</c> if the user chose to keep the launcher open.</returns>
    public async Task<bool> TryCloseAsync()
    {
        if (StrideVersions.Any(v => v.IsProcessing))
        {
            var buttons = new[]
            {
                new DialogButtonInfo
                {
                    Content = Strings.CloseAnyway,
                    Result = CloseAnywayResult,
                },
                new DialogButtonInfo
                {
                    Content = Strings.KeepLauncherOpen,
                    IsDefault = true,
                    IsCancel = true,
                    Key = "Escape",
                    Result = KeepOpenResult,
                },
            };

            var result = await ServiceProvider.Get<IDialogService>().MessageBoxAsync(
                Strings.CloseLauncherInProgressMessage,
                buttons,
                MessageBoxImage.Warning);

            if (result == KeepOpenResult)
            {
                return false;
            }
        }

        _settings.ActiveVersion = ActiveVersion?.Name ?? string.Empty;
        _settings.Save();
        return true;
    }

    internal void AddVersionForTest(StrideVersionViewModel version) => strideVersions.Add(version);

    private void DisplayReleaseAnnouncement()
    {
    }

    void IPackagesLogger.Log(MessageLevel level, string message)
    {
        lock (logMessages)
        {
            logMessages.Add((DateTime.Now, level, message));
        }
    }

    Task IPackagesLogger.LogAsync(MessageLevel level, string message)
    {
        ((IPackagesLogger)this).Log(level, message);
        return Task.CompletedTask;
    }
}
