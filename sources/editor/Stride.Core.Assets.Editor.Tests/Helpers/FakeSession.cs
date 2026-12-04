// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Specialized;
using System.Reflection;
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Editor.Components.Properties;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Quantum;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Presentation.Collections;
using Stride.Core.Presentation.Dirtiables;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Storage;
using Stride.Core.Assets.Editor.ViewModels.Progress;
using Stride.Core.Assets.Presentation.Components.Properties;
using Stride.Core.Assets.Presentation.Services;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels.Logs;

namespace Stride.Core.Assets.Editor.Tests.Helpers;

/// <summary>
/// A session without any UI, for the tests of the session objects. It records what they ask of it.
/// </summary>
public sealed class FakeSession : ISessionViewModel, ISessionInternals
{
    public const string LocalPackagesCategory = "Local packages";
    public const string StorePackagesCategory = "External packages";

    private readonly Dictionary<AssetId, AssetViewModel> assets = [];
    private readonly List<Task> backgroundWork = [];
    private readonly Dictionary<string, PackageCategoryViewModel> packageCategories;

    public FakeSession()
        : this(null)
    {
    }

    /// <summary>
    /// Creates a session whose service provider holds <paramref name="pluginService"/> instead of <see cref="Plugins"/>, for example only
    /// the part of the plugin service that the session objects use (<see cref="Stride.Core.Assets.Presentation.Services.IPresentationPluginService"/>),
    /// and <paramref name="dispatcher"/> instead of one that runs everything at once.
    /// </summary>
    public FakeSession(object? pluginService, IDispatcherService? dispatcher = null)
    {
        Dialogs = DialogRecorder.Create();
        ServiceProvider = new ViewModelServiceProvider(
        [
            dispatcher ?? new NullDispatcherService(),
            UndoRedo,
            pluginService ?? Plugins,
            ProgressWindows,
            Thumbnails,
            Dialogs,
        ]);
        // The categories are session objects too, they need the service provider
        packageCategories = new Dictionary<string, PackageCategoryViewModel>
        {
            [LocalPackagesCategory] = new(LocalPackagesCategory, this),
            [StorePackagesCategory] = new(StorePackagesCategory, this),
        };
        GraphContainer = new AssetPropertyGraphContainer(new AssetNodeContainer { NodeBuilder = { NodeFactory = new AssetNodeFactory() } });
        AssetNodeContainer = new SessionNodeContainer(this);
    }

    public UndoRedoService UndoRedo { get; } = new(100);

    public FakePluginService Plugins { get; } = new();

    public TestProgressWindowService ProgressWindows { get; } = new();

    public FakeThumbnailDataFactory Thumbnails { get; } = new();

    public IDialogService2 Dialogs { get; }

    /// <summary>
    /// Gets the messages that the session objects showed with a blocking message box.
    /// </summary>
    public IReadOnlyList<string> Messages => ((DialogRecorder)(object)Dialogs).Messages;

    public FakeAssetLog Log { get; } = new();

    public List<IReadOnlyCollection<AssetViewModel>> NotifiedAssetChanges { get; } = [];

    public int RootAssetSelectionRefreshes { get; private set; }

    public IEnumerable<IDirtiable> Dirtiables { get; set; } = [];

    public IViewModelServiceProvider ServiceProvider { get; }

    public IDispatcherService Dispatcher => ServiceProvider.Get<IDispatcherService>();

    public UFile SolutionPath { get; set; } = null!;

    public ProjectViewModel CurrentProject { get; set; } = null!;

    public IReadOnlyDictionary<string, PackageCategoryViewModel> PackageCategories => packageCategories;

    public IObservableCollection<PackageViewModel> StorePackages { get; } = new ObservableList<PackageViewModel>();

    public IObservableCollection<PackageViewModel> LocalPackages { get; } = new ObservableList<PackageViewModel>();

    public IEnumerable<PackageViewModel> AllPackages => LocalPackages.Concat(StorePackages);

    public IEnumerable<AssetViewModel> AllAssets => assets.Values;

    /// <summary>
    /// Gets a dependency manager that finds no dependency: the dependency view models of the assets query the manager of their
    /// session, also when the update of another session processes them (the set of assets to update is shared by every session).
    /// </summary>
    public IAssetDependencyManager DependencyManager { get; } = new NoDependencyManager();

    public AssetPropertyGraphContainer GraphContainer { get; }

    public SessionNodeContainer AssetNodeContainer { get; }

    public IAssetCollectionViewModel ActiveAssetView => null!;

    public ISessionObjectPropertiesViewModel AssetViewProperties => null!;

    public IAssetSourceTrackerViewModel SourceTracker { get; set; } = null!;

    public IAssetLogViewModel AssetLog => Log;

    public bool IsInFixupAssetContext => false;

    public bool HasAssetReplacements => false;

#pragma warning disable CS0067 // Raised by the editor's session only
    public event EventHandler<AssetChangedEventArgs>? AssetPropertiesChanged;

    public event EventHandler<NotifyCollectionChangedEventArgs>? DeletedAssetsChanged;

    public event EventHandler<SessionStateChangedEventArgs>? SessionStateChanged;
#pragma warning restore CS0067

    public AssetViewModel GetAssetById(AssetId id) => assets.GetValueOrDefault(id)!;

    /// <summary>
    /// Gets or sets the type of the view models of the assets: a generic definition takes the type of the asset.
    /// </summary>
    public Type AssetViewModelType { get; set; } = typeof(AssetViewModel<>);

    public Type GetAssetViewModelType(AssetItem assetItem) => AssetViewModelType;

    public void NotifyAssetPropertiesChanged(IReadOnlyCollection<AssetViewModel> assets) => NotifiedAssetChanges.Add(assets);

    public Task NotifyAssetPropertiesChangedAsync(IReadOnlyCollection<AssetViewModel> assets)
    {
        NotifyAssetPropertiesChanged(assets);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Gets the work that the session objects run in the background (<see cref="TrackBackgroundWork"/>), for the tests to
    /// wait for it.
    /// </summary>
    public Task BackgroundWork
    {
        get
        {
            lock (backgroundWork)
                return Task.WhenAll(backgroundWork.ToList());
        }
    }

    public Task TrackBackgroundWork(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (backgroundWork)
            backgroundWork.Add(task);
        return task;
    }

    public void UpdateHasUnsavedChanges()
    {
    }

    public IEnumerable<TemplateDescription> FindTemplates(TemplateScope scope) => [];

    public void CheckConsistency() => throw new NotSupportedException();

    public void CheckAssetReplacements(AssetViewModel? changedAsset = null)
    {
    }

    public PackageViewModel GetDefaultRootAssetTarget(IReadOnlyCollection<AssetViewModel> assets) => throw new NotSupportedException();

    public void ToggleRootAsset(IReadOnlyCollection<AssetViewModel> assets, PackageViewModel target) => throw new NotSupportedException();

    public void RefreshRootAssetSelection() => RootAssetSelectionRefreshes++;

    public void RegisterAsset(AssetViewModel asset) => assets.Add(asset.Id, asset);

    public void UnregisterAsset(AssetViewModel asset) => assets.Remove(asset.Id);

    public void SetFileDeletedOutside(UFile filePath, bool deletedOutside) { }

    public Task LoadAddedDependencies(LoggerResult loggerResult) => throw new NotSupportedException();

    /// <summary>
    /// Creates a package of the solution (editable), with its assets ready.
    /// </summary>
    public PackageViewModel CreateLocalPackage(string name)
    {
        var path = new UFile($"/fake/{name}/{name}.sdpkg");
        var package = new Package { FullPath = path, State = PackageState.AssetsReady };
        return new PackageViewModel(this, new SolutionProject(package, Guid.NewGuid(), path), false);
    }

    /// <summary>
    /// Creates a package that does not belong to the solution (read-only).
    /// </summary>
    public PackageViewModel CreateStorePackage(string name)
    {
        var package = new Package { FullPath = new UFile($"/fake/{name}/{name}.sdpkg"), State = PackageState.AssetsReady };
        return new PackageViewModel(this, new StandalonePackage(package), false);
    }
}

public sealed class NoDependencyManager : IAssetDependencyManager
{
    public AssetDependencies? ComputeDependencies(AssetId assetId, AssetDependencySearchOptions dependenciesOptions = AssetDependencySearchOptions.All, ContentLinkType linkTypes = ContentLinkType.Reference, HashSet<AssetId>? visited = null) => null;
}

public sealed class FakePluginService : IAssetsPluginService
{
    public List<Type> PrimitiveTypes { get; } = [];

    public List<AssetsPlugin> Plugins { get; } = [];

    IReadOnlyList<AssetsPlugin> IAssetsPluginService.Plugins => Plugins;

    public IEnumerable<Type> GetPrimitiveTypes(ISessionViewModel session) => PrimitiveTypes;

    public IEnumerable<PackageSettingsEntry> GetProfileSettings() => [];

    public bool HasImagesForEnum(ISessionViewModel? session, Type enumType) => false;

    public object? GetImageForEnum(ISessionViewModel? session, object value) => null;

    public bool HasEditorView(ISessionViewModel session, Type viewModelType) => false;

    public Type? GetAssetViewModelType(Type assetType) => assetType == typeof(TestFailingAsset) ? typeof(TestFailingAssetViewModel) : null;

    public Type? GetEditorViewModelType(Type viewModelType) => null;

    public Type? GetEditorViewType(Type editorViewModelType) => null;

    public Type? GetPreviewViewModelType(Type previewType) => null;

    public Type? GetPreviewViewType(Type previewType) => null;

    public void RegisterSession(ISessionViewModel session, ILogger logger)
    {
    }

    public void InitializeSession(ISessionViewModel session)
    {
        // The old plugin API, which the editor still supports, is obsolete
#pragma warning disable STRPLUGIN003
        foreach (var plugin in Plugins)
            plugin.InitializeSession(session);
#pragma warning restore STRPLUGIN003
    }
}

public sealed class FakeThumbnailDataFactory : IThumbnailDataFactory
{
    public List<object> ResourceKeys { get; } = [];

    public ThumbnailData CreateFromResource(ObjectId thumbnailId, object resourceKey)
    {
        ResourceKeys.Add(resourceKey);
        return new FakeThumbnailData(thumbnailId, resourceKey);
    }

    /// <summary>
    /// Gets the streams of the thumbnails created from an encoded image.
    /// </summary>
    public List<Stream> Streams { get; } = [];

    public ThumbnailData CreateFromStream(ObjectId thumbnailId, Stream imageStream)
    {
        Streams.Add(imageStream);
        return new FakeThumbnailData(thumbnailId, imageStream);
    }
}

/// <summary>
/// A thumbnail whose image is the object it was built from.
/// </summary>
public sealed class FakeThumbnailData(ObjectId thumbnailId, object image) : ThumbnailData(thumbnailId)
{
    public int FreeCount { get; private set; }

    protected override object BuildImageSource() => image;

    protected override void FreeBuildingResources() => FreeCount++;
}

public sealed class FakeAssetLog : IAssetLogViewModel
{
    private readonly Dictionary<LogKey, LoggerResult> loggers = [];

    public List<LogKey> Cleared { get; } = [];

    public LoggerResult this[LogKey key] => loggers[key];

    public Logger GetLogger(LogKey key, bool create = true)
    {
        if (!loggers.TryGetValue(key, out var logger) && create)
            loggers.Add(key, logger = new LoggerResult());
        return logger!;
    }

    public void ClearMessages(LogKey key)
    {
        Cleared.Add(key);
        if (loggers.TryGetValue(key, out var logger))
            logger.Clear();
    }
}

/// <summary>
/// A dialog service that records the blocking message boxes and answers OK; the other dialogs are not supported.
/// </summary>
public class DialogRecorder : DispatchProxy
{
    public List<string> Messages { get; } = [];

    public static IDialogService2 Create() => Create<IDialogService2, DialogRecorder>();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IDialogService2.BlockingMessageBox) && targetMethod.ReturnType == typeof(MessageBoxResult))
        {
            Messages.Add((string)args![0]!);
            return MessageBoxResult.OK;
        }
        throw new NotSupportedException($"{targetMethod?.Name} is not supported by the fake dialog service.");
    }
}
