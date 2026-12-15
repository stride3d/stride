using System.IO;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Threading;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.Core.Settings;

namespace Stride.GameStudio.Preview;

/// <summary>Shows project-owned source assets alongside the content in their physical game folders.</summary>
internal sealed class ProjectSourceFolders : IDisposable
{
    private static readonly SettingsKey<bool> SearchProjectKey = new("Preview/AssetView/SearchProject", PackageUserSettings.SettingsContainer, false)
    {
        DisplayName = "Search entire project",
        Description = "Apply active Asset View filters across the project. Turn off to use the current folder setting. GameStudio remembers this choice for this project."
    };
    private readonly SessionViewModel session;
    private readonly Dispatcher dispatcher;
    private readonly HashSet<DirectoryBaseViewModel> sources = [];
    private readonly Dictionary<DirectoryBaseViewModel, List<DirectoryBaseViewModel>> directoriesByLocation = [];
    private readonly List<INotifyCollectionChanged> folderLists = [];
    private readonly ProjectAssetCreation creation;
    private readonly ICollectionView results;
    internal AssetResultTiles Tiles { get; }
    private readonly Predicate<object>? originalFilter;
    private string[] searchWords = [];
    private DispatcherOperation? pendingSearch;
    private DispatcherOperation? refresh;
    private bool updating, disposed, searchProject, showingProject;
    private readonly NotifyCollectionChangedEventHandler nativeAssetsChanged, nativeFoldersChanged;
    internal static ProjectViewModel? FindGameProject(SessionViewModel session) =>
        session.CurrentProject ?? session.LocalPackages.OfType<ProjectViewModel>().FirstOrDefault(project => project.Package.AssetFolders.Count > 0);
    private ProjectViewModel? GameProject => FindGameProject(session);
    internal PackageUserSettings? UserSettings => GameProject?.UserSettings;

    internal bool SearchProject
    {
        get => searchProject;
        set
        {
            if (searchProject == value) return;
            searchProject = value;
            QueueRefresh();
            if (UserSettings is not { } settings) return;
            settings.SetValue(SearchProjectKey, value);
            if (!settings.Save())
                GlobalLogger.GetLogger("Asset View").Warning("Could not save the Project search preference.");
        }
    }

    // Preserve Stride's subscriptions to the selected content directories when refreshing the tiles.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UpdateAssetsCollection")]
    private static extern void SetVisibleAssets(AssetCollectionViewModel view, ICollection<AssetViewModel> assets, bool clearMonitoredDirectory);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "monitoredDirectories")]
    private static extern ref HashSet<DirectoryBaseViewModel> MonitoredFolders(AssetCollectionViewModel view);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UpdateLocations")]
    private static extern void RestoreFolderScope(AssetCollectionViewModel view);

    internal ProjectSourceFolders(SessionViewModel session, Dispatcher dispatcher)
    {
        this.session = session;
        this.dispatcher = dispatcher;
        searchProject = UserSettings?.GetValue(SearchProjectKey) ?? false;
        var view = session.ActiveAssetView;
        results = CollectionViewSource.GetDefaultView(view.FilteredContent);
        originalFilter = results.Filter;
        Tiles = new(results, dispatcher);
        nativeAssetsChanged = NativeCollectionHandler(view, "AssetsCollectionInDirectoryChanged");
        nativeFoldersChanged = NativeCollectionHandler(view, "SubDirectoriesCollectionInDirectoryChanged");
        view.FilteredContent.CollectionChanged += FilteredContentChanged;
        view.PropertyChanged += ViewPropertyChanged;
        session.LocalPackages.CollectionChanged += ProjectFoldersChanged;
        session.ActiveAssetView.Assets.CollectionChanged += Changed;
        IndexProjectFolders();
        creation = new ProjectAssetCreation(session.ActiveAssetView, ResolveCreationDirectory);
        view.SelectedLocations.CollectionChanged += Changed;
        UpdateSearch(view.AssetFilterPattern);
        QueueRefresh();
    }

    internal object? ResolveFolder(string? path, bool nearestParent = false)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || session.AllPackages.FirstOrDefault(p => p.Name == parts[0]) is not { } package) return null;
        if (parts.Length == 1) return package;
        DirectoryBaseViewModel? folder = parts[1] == package.AssetMountPoint.Name
            ? package.AssetMountPoint : package.MountPoints.FirstOrDefault(m => m.Name == parts[1]);
        if (folder == null) return nearestParent ? package : null;
        foreach (var name in parts.Skip(2))
        {
            if (folder.GetDirectory(name) is not { } child) return nearestParent ? folder : null;
            folder = child;
        }
        return folder;
    }

    internal DirectoryBaseViewModel ResolveCreationDirectory(Type assetType, DirectoryBaseViewModel selected)
    {
        if (selected.Package is not ProjectViewModel project) return selected;
        bool sourceAsset = typeof(IProjectAsset).IsAssignableFrom(assetType);
        if (sourceAsset && selected.Root is AssetMountPointViewModel)
        {
            var assetRoot = ProjectRelativeFolder(project, project.Package.GetDefaultAssetFolder().ToString());
            if (assetRoot != null)
                return project.GetOrCreateProjectDirectory(Combine(assetRoot, selected.Path), false);
        }
        if (!sourceAsset && selected.Root is ProjectCodeViewModel)
        {
            foreach (var root in AssetRoots(project).OrderByDescending(path => path.Length))
            {
                if (root.Length != 0 && !IsWithin(selected.Path.TrimEnd('/'), root)) continue;
                var relative = selected.Path[root.Length..].Trim('/');
                return relative.Length == 0 ? project.AssetMountPoint : project.GetOrCreateAssetDirectory(relative, false);
            }
        }
        return selected;
    }

    internal DirectoryBaseViewModel VisibleFolder(DirectoryBaseViewModel source) =>
        directoriesByLocation.FirstOrDefault(pair => pair.Value.Contains(source)).Key ?? source;

    internal void RevealResult(DirectoryBaseViewModel folder, SessionObjectViewModel item)
    {
        EnterFolder(folder, reveal: true);
        var view = session.ActiveAssetView;
        if (view.FilteredContent.Contains(item)) ((System.Collections.IList)view.SelectedContent).Add(item);
    }

    internal FolderNavigationHistory.Search? CaptureSearch(object result)
    {
        var view = session.ActiveAssetView;
        if (string.IsNullOrEmpty(view.AssetFilterPattern) && !view.CurrentAssetFilters.Any(f => f.IsActive)) return null;
        var filters = view.CurrentAssetFilters.Where(f => !f.IsReadOnly).Select(f =>
            new FolderNavigationHistory.Filter(f.Category, f.DisplayName, f.Filter, f.IsActive)).ToArray();
        return new(view.AssetFilterPattern ?? "", SearchProject, filters,
            result is AssetViewModel asset ? (Guid)asset.Id : null,
            result is DirectoryBaseViewModel folder ? FolderNavigationHistory.FolderPath(folder) : null);
    }

    internal object? RestoreSearch(FolderNavigationHistory.Search? search)
    {
        var view = session.ActiveAssetView;
        view.AssetFilterPattern = search?.Query ?? "";
        view.ClearAssetFilters();
        if (search != null)
        {
            SearchProject = search.Project;
            // AddAssetFilter inserts at the front and activates each filter.
            foreach (var saved in search.Filters.Reverse())
            {
                var filter = new AssetCollectionViewModel.AssetFilterViewModel(view, saved.Category, saved.DisplayName, saved.Value);
                view.AddAssetFilter(filter);
                filter.IsActive = saved.Active;
            }
        }
        SynchronizeResults();
        view.ClearSelection();
        object? selected = null;
        if (search?.AssetId is { } id) selected = session.GetAssetById((AssetId)id);
        else if (search?.Folder is { } folder) selected = ResolveFolder(folder);
        if (selected == null || !Tiles.Items.Contains(selected)) return null;
        ((System.Collections.IList)view.SelectedContent).Add(selected);
        return selected;
    }

    internal void EnterFolder(DirectoryBaseViewModel folder, bool reveal = false)
    {
        var view = session.ActiveAssetView;
        view.AssetFilterPattern = "";
        if (view.CurrentAssetFilters.Any(f => f.IsActive)) view.ClearAssetFilters();
        // GameStudio shows the Asset View tab on a location change. A reveal must also
        // bring it forward when another tab is covering the already-selected folder.
        if (reveal || view.SelectedLocations.Count != 1 || view.SelectedLocations[0] != folder)
        {
            view.SelectedLocations.Clear();
            view.SelectedLocations.Add(folder);
        }
        // Finish adding mirrored script assets before selecting the tile. Native SelectAssets
        // would navigate back to the script's Code mount instead of its visible Assets folder.
        SynchronizeResults();
        view.ClearSelection();
    }

    private void SynchronizeResults()
    {
        pendingSearch?.Abort();
        ApplyPendingSearch();
        refresh?.Abort();
        Refresh();
        Tiles.Synchronize();
    }

    private static bool IsWithin(string path, string parent) =>
        path == parent || path.StartsWith(parent.TrimEnd('/') + "/", StringComparison.Ordinal);

    private static NotifyCollectionChangedEventHandler NativeCollectionHandler(AssetCollectionViewModel view, string name) =>
        typeof(AssetCollectionViewModel).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<NotifyCollectionChangedEventHandler>(view);

    private bool HasProjectFilter => searchProject && (searchWords.Length != 0 || session.ActiveAssetView.CurrentAssetFilters.Any(f => f.IsActive));

    private void UpdateSearch(string? pattern)
    {
        var words = (pattern ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (searchWords.SequenceEqual(words, StringComparer.OrdinalIgnoreCase)) return;
        // Filter the displayed tiles, including directories. Only a committed suggestion
        // belongs in Stride's saved filter tags.
        bool wasEmpty = searchWords.Length == 0;
        searchWords = words;
        // Queue the scope change first so the tile diff sees the final project or folder.
        if (HasProjectFilter != showingProject) QueueRefresh();
        if (words.Length == 0) results.Filter = originalFilter;
        else if (wasEmpty) results.Filter = MatchesQuery;
        else
        {
            // A WPF Refresh discards the realized tiles, even if precisely the same
            // objects match. Compare against the displayed set, including after a rename.
            var visible = results.Cast<object>().ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var item in session.ActiveAssetView.FilteredContent)
            {
                if (MatchesQuery(item) == visible.Contains(item)) continue;
                results.Refresh();
                break;
            }
        }
    }

    private bool MatchesQuery(object item)
    {
        if (item is not SessionObjectViewModel entry || originalFilter?.Invoke(item) == false) return false;
        var name = entry.Name;
        foreach (var word in searchWords)
            if (!name.Contains(word, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private void ApplyPendingSearch()
    {
        pendingSearch = null;
        UpdateSearch(session.ActiveAssetView.AssetFilterPattern);
    }

    private void FilteredContentChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // Stride rebuilds the results both when filters change and when an existing filter is toggled.
        if (!updating && HasProjectFilter != showingProject) QueueRefresh();
    }

    private void ViewPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AssetCollectionViewModel.AssetFilterPattern) && pendingSearch == null)
            // Keep text and suggestions synchronous, then update the tiles once before layout.
            pendingSearch = dispatcher.InvokeAsync(ApplyPendingSearch, DispatcherPriority.DataBind);
        // Stride rebuilds its directory subscriptions on navigation, even between two empty folders.
        if (showingProject && args.PropertyName == nameof(AssetCollectionViewModel.AssetCount)) QueueRefresh();
    }

    private void ProjectFoldersChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // A project reload can replace the Code mount and its entire set of directory objects.
        dispatcher.InvokeAsync(() =>
        {
            if (disposed) return;
            IndexProjectFolders();
            QueueRefresh();
        }, DispatcherPriority.DataBind);
    }

    private static string Combine(string parent, string child) => (parent.TrimEnd('/') + "/" + child.Trim('/')).Trim('/');

    private static string? ProjectRelativeFolder(ProjectViewModel project, string folder)
    {
        var projectDirectory = Path.GetDirectoryName(project.ProjectPath.ToOSPath())!;
        var packageDirectory = Path.GetDirectoryName(project.Package.FullPath.ToOSPath())!;
        var path = Path.GetRelativePath(projectDirectory, Path.GetFullPath(folder, packageDirectory)).Replace(Path.DirectorySeparatorChar, '/');
        if (Path.IsPathRooted(path) || path == ".." || path.StartsWith("../", StringComparison.Ordinal)) return null;
        return path == "." ? "" : path;
    }

    private static IEnumerable<string> AssetRoots(ProjectViewModel project) =>
        project.Package.AssetFolders.Select(folder => ProjectRelativeFolder(project, folder.Path.ToString())).OfType<string>();

    private void IndexProjectFolders()
    {
        foreach (var folders in folderLists) folders.CollectionChanged -= ProjectFoldersChanged;
        folderLists.Clear();
        directoriesByLocation.Clear();
        foreach (var project in session.LocalPackages.OfType<ProjectViewModel>())
        {
            foreach (var path in AssetRoots(project))
            {
                var root = path.Length == 0 ? project.Code : project.Code.GetDirectory(path);
                if (root != null) Index(project, root, "");
            }
        }

        void Index(ProjectViewModel project, DirectoryBaseViewModel source, string relativePath)
        {
            var location = relativePath.Length == 0 ? project.AssetMountPoint : project.GetOrCreateAssetDirectory(relativePath, false);
            if (!directoriesByLocation.TryGetValue(location, out var owners))
                directoriesByLocation.Add(location, owners = []);
            owners.Add(source);
            var children = (INotifyCollectionChanged)source.SubDirectories;
            children.CollectionChanged += ProjectFoldersChanged;
            folderLists.Add(children);
            foreach (var child in source.SubDirectories) Index(project, child, Combine(relativePath, child.Name));
        }
    }

    private void Changed(object? sender, NotifyCollectionChangedEventArgs args) => QueueRefresh();

    private void QueueRefresh()
    {
        if (!disposed && !updating && refresh is null)
            refresh = dispatcher.InvokeAsync(Refresh, DispatcherPriority.DataBind);
    }

    private void Refresh()
    {
        refresh = null;
        foreach (var source in sources) source.Assets.CollectionChanged -= Changed;
        sources.Clear();

        var view = session.ActiveAssetView;
        updating = true;
        try
        {
            bool wasProject = showingProject;
            showingProject = HasProjectFilter;
            if (wasProject && !showingProject) RestoreFolderScope(view);

            IReadOnlyCollection<DirectoryBaseViewModel> directories;
            bool scopeChanged = false;
            if (showingProject)
            {
                var folders = new List<DirectoryBaseViewModel>();
                foreach (var package in session.LocalPackages) package.AssetMountPoint.GetDirectoryHierarchy(folders);
                directories = folders;
                scopeChanged = SetProjectFolderScope(view, folders.ToHashSet());
            }
            else directories = view.GetSelectedDirectories(view.DisplayLocationContentRecursively);

            foreach (var directory in directories)
            {
                if (directoriesByLocation.TryGetValue(directory, out var owners)) sources.UnionWith(owners);
            }
            foreach (var source in sources) source.Assets.CollectionChanged += Changed;
            if (!showingProject && sources.Count == 0) return;
            var visible = directories.Concat(sources).SelectMany(directory => directory.Assets).ToHashSet();
            if (scopeChanged || !visible.SetEquals(view.Assets)) SetVisibleAssets(view, visible, false);
        }
        finally { updating = false; }
    }

    // The native view uses the same directory set for live asset notifications and matching folder tiles.
    private bool SetProjectFolderScope(AssetCollectionViewModel view, HashSet<DirectoryBaseViewModel> folders)
    {
        var monitored = MonitoredFolders(view);
        if (monitored.SetEquals(folders)) return false;
        foreach (var folder in monitored.Except(folders).ToArray())
        {
            folder.Assets.CollectionChanged -= nativeAssetsChanged;
            ((INotifyCollectionChanged)folder.SubDirectories).CollectionChanged -= nativeFoldersChanged;
            monitored.Remove(folder);
        }
        foreach (var folder in folders)
        {
            if (!monitored.Add(folder)) continue;
            folder.Assets.CollectionChanged += nativeAssetsChanged;
            ((INotifyCollectionChanged)folder.SubDirectories).CollectionChanged += nativeFoldersChanged;
        }
        return true;
    }

    public void Dispose()
    {
        disposed = true;
        creation.Dispose();
        Tiles.Dispose();
        pendingSearch?.Abort();
        refresh?.Abort();
        var view = session.ActiveAssetView;
        view.FilteredContent.CollectionChanged -= FilteredContentChanged;
        view.PropertyChanged -= ViewPropertyChanged;
        if (searchWords.Length != 0) results.Filter = originalFilter;
        session.LocalPackages.CollectionChanged -= ProjectFoldersChanged;
        foreach (var folders in folderLists) folders.CollectionChanged -= ProjectFoldersChanged;
        view.SelectedLocations.CollectionChanged -= Changed;
        session.ActiveAssetView.Assets.CollectionChanged -= Changed;
        foreach (var source in sources) source.Assets.CollectionChanged -= Changed;
        if (showingProject && !dispatcher.HasShutdownStarted && ReferenceEquals(SessionViewModel.Instance, session))
            RestoreFolderScope(view);
    }
}
