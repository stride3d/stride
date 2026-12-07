// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Stride.Core;
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Diagnostics;
using Stride.Core.Assets.Tracking;
using Stride.Core.Solutions;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Packages;
using Stride.Core.Reflection;
using Stride.Core.Serialization;
using static Stride.Core.Assets.PackageSession;
using ILogger = Stride.Core.Diagnostics.ILogger;

namespace Stride.Core.Assets;

record AssetLoadingInfo(PackageSession session, ILogger log, Package package, PackageLoadParameters loadParameters, List<PendingPackageUpgrade> pendingPackageUpgrades, PackageLoadParameters newLoadParameters);

public abstract class PackageContainer
{
    public PackageContainer(Package package)
    {
        Package = package;
        Package.Container = this;
        AssetNamespace = ResolveAssetNamespace(package.AssetNamespace, package.Meta.Name);
    }

    /// <summary>
    /// Gets the session.
    /// </summary>
    public PackageSession? Session { get; private set; }

    public Package Package { get; }

    /// <summary>
    /// Resolved asset URL namespace: this package's asset locations are rooted under /Namespace/; null = bare URLs.
    /// </summary>
    public string? AssetNamespace { get; set; }

    /// <summary>Qualifies an unqualified asset URL under this package's namespace (no-op when bare).</summary>
    public UFile Qualify(UFile url) => new(AssetNamespaceHelper.Qualify(url.FullPath, AssetNamespace));

    /// <summary>Unqualifies an asset URL under this package's namespace (no-op when bare or not under it).</summary>
    public UFile Unqualify(UFile url) => new(AssetNamespaceHelper.Unqualify(url.FullPath, AssetNamespace));

    /// <summary>
    /// Resolves an asset namespace declaration: unset = the package name (namespacing is always on
    /// for named packages; nameless packages stay bare), any other value = that custom prefix.
    /// Legacy true/false sentinels resolve like unset.
    /// </summary>
    public static string? ResolveAssetNamespace(string? declaration, string? packageName)
    {
        if (string.IsNullOrEmpty(declaration)
            || string.Equals(declaration, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(declaration, "false", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrEmpty(packageName) ? null : packageName;
        return declaration;
    }

    public ObservableCollection<DependencyRange> DirectDependencies { get; } = [];

    public ObservableCollection<Dependency> FlattenedDependencies { get; } = [];

    /// <summary>
    /// Saves this package and all dirty assets. See remarks.
    /// </summary>
    /// <param name="log">The log.</param>
    /// <param name="saveParameters">The package save options, if specified.</param>
    /// <exception cref="System.ArgumentNullException">log</exception>
    /// <remarks>When calling this method directly, it does not handle moving assets between packages.
    /// Call <see cref="PackageSession.Save" /> instead.</remarks>
    public void Save(ILogger log, PackageSaveParameters? saveParameters = null)
    {
        ArgumentNullException.ThrowIfNull(log);

        if (Package.FullPath is null)
        {
            log.Error(Package, null, AssetMessageCode.PackageCannotSave, "null");
            return;
        }

        saveParameters ??= PackageSaveParameters.Default();

        // Use relative paths when saving
        var analysis = new PackageAnalysis(Package, new PackageAnalysisParameters()
        {
            SetDirtyFlagOnAssetWhenFixingUFile = false,
            ConvertUPathTo = UPathType.Relative,
            IsProcessingUPaths = true,
        });
        analysis.Run(log);

        var assetsFiltered = false;
        try
        {
            // Update source folders
            Package.UpdateSourceFolders(Package.Assets);

            if (Package.IsDirty)
            {
                List<UFile> filesToDeleteLocal;
                var filesToDelete = Package.FilesToDelete;
                lock (filesToDelete)
                {
                    filesToDeleteLocal = [.. filesToDelete];
                    filesToDelete.Clear();
                }

                try
                {
                    SavePackage();

                    // Move the package if the path has changed
                    if (Package.PreviousPackagePath is not null && Package.PreviousPackagePath != Package.FullPath)
                    {
                        filesToDeleteLocal.Add(Package.PreviousPackagePath);
                    }
                    Package.PreviousPackagePath = Package.FullPath;

                    Package.IsDirty = false;
                }
                catch (Exception ex)
                {
                    log.Error(Package, null, AssetMessageCode.PackageCannotSave, ex, Package.FullPath);
                    return;
                }

                // Delete obsolete files
                foreach (var file in filesToDeleteLocal)
                {
                    if (File.Exists(file.FullPath))
                    {
                        try
                        {
                            Session?.UpgradeBackup?.Snapshot(file.ToOSPath());
                            File.Delete(file.FullPath);
                        }
                        catch (Exception ex)
                        {
                            log.Error(Package, null, AssetMessageCode.AssetCannotDelete, ex, file.FullPath);
                        }
                    }
                }
            }

            //batch projects
            var vsProjs = new Dictionary<string, Microsoft.Build.Evaluation.Project>();

            foreach (var asset in Package.Assets)
            {
                if (asset.IsDirty)
                {
                    if (saveParameters.AssetFilter?.Invoke(asset) ?? true)
                    {
                        Package.SaveSingleAsset_NoUpdateSourceFolder(asset, log);
                    }
                    else
                    {
                        assetsFiltered = true;
                    }
                }

                // Add new files to .csproj
                if (asset.Asset is IProjectAsset)
                {
                    var projectFullPath = (asset.Package.Container as SolutionProject)?.FullPath;
                    var projectInclude = asset.GetProjectInclude();

                    if (!vsProjs.TryGetValue(projectFullPath, out var project))
                    {
                        project = VSProjectHelper.LoadProject(projectFullPath);
                        vsProjs.Add(projectFullPath, project);
                    }

                    //check if the item is already there, this is possible when saving the first time when creating from a template
                    // Note: if project has auto items, no need to add it
                    if (project.Items.All(x => x.EvaluatedInclude != projectInclude)
                        && (string.Compare(project.GetPropertyValue("EnableDefaultCompileItems"), "true", true, CultureInfo.InvariantCulture) != 0))
                    {
                        project.AddItem("Compile", projectInclude);
                    }
                }
            }

            foreach (var project in vsProjs.Values)
            {
                if (project.IsDirty)
                    Session?.UpgradeBackup?.Snapshot(project.FullPath);
                project.Save();
                project.ProjectCollection.UnloadAllProjects();
                project.ProjectCollection.Dispose();
            }

            // If some assets were filtered out, Assets is still dirty
            Package.Assets.IsDirty = assetsFiltered;
        }
        finally
        {
            // Rollback all relative UFile to absolute paths
            analysis.Parameters.ConvertUPathTo = UPathType.Absolute;
            analysis.Run();
        }
    }

    protected virtual void SavePackage()
    {
        // The session renames Meta.Name to the csproj-derived identity; the file keeps its authored name
        var sessionName = Package.Meta.Name;
        if (Package.AuthoredName is not null)
            Package.Meta.Name = Package.AuthoredName;
        try
        {
            AssetFileSerializer.Save(Package.FullPath, Package, null);
        }
        finally
        {
            Package.Meta.Name = sessionName;
        }
    }

    internal void SetSessionInternal(PackageSession? session)
    {
        Session = session;
    }
}

public class StandalonePackage : PackageContainer
{
    public StandalonePackage(Package package)
        : base(package)
    {
    }

    /// <summary>
    /// Optional list of assemblies to load, typically filled using NuGet.
    /// </summary>
    public List<string> Assemblies { get; } = [];

    /// <summary>
    /// True for packages pulled in as NuGet dependencies, false for the built project chain.
    /// </summary>
    public bool IsDependencyPackage { get; set; }

    /// <summary>
    /// True for a package loaded because another package declared it as a companion, or a companion that another
    /// companion depends on.
    /// </summary>
    public bool IsCompanionPackage { get; set; }

    /// <summary>
    /// True for a dev-redirect package: a stub in the package store that loads the package from its source tree.
    /// </summary>
    public bool IsDevRedirectPackage { get; set; }

    public override string ToString() => $"Package: {Package.Meta.Name}";
}

public enum DependencyType
{
    Package,
    Project,
}

public class Dependency
{
    public Dependency(string name, PackageVersion version, DependencyType type)
    {
        Name = name;
        Version = version;
        Type = type;
    }

    public Dependency(Package package) : this(package.Meta.Name, package.Meta.Version, DependencyType.Package)
    {
        Package = package;
    }

    public string Name { get; set; }

    public string MSBuildProject { get; set; }

    public PackageVersion Version { get; set; }

    public DependencyType Type { get; set; }

    public Package Package { get; set; }

    public List<string> Assemblies { get; } = [];

    /// <summary>The folder the project's restore extracted the package to, as its lock file names it; null when unknown.</summary>
    internal string? PackageDirectory { get; set; }

    public override string ToString()
    {
        return $"{Name} {Version} ({Type})";
    }
}

public class DependencyRange
{
    public DependencyRange(string name, PackageVersionRange versionRange, DependencyType type)
    {
        Name = name;
        VersionRange = versionRange;
        Type = type;
    }

    public string Name { get; set; }

    public string MSBuildProject { get; set; }

    public PackageVersionRange VersionRange { get; set; }

    public DependencyType Type { get; set; }
}

public class SolutionProject : PackageContainer
{
    protected SolutionProject(Package package) : base(package)
    {
        DirectDependencies.CollectionChanged += DirectDependencies_CollectionChanged;
    }

    public SolutionProject(Package package, Guid projectGuid, string fullPath)
        : this(package)
    {
        VSProject = new Project(projectGuid, KnownProjectTypeGuid.CSharp, Path.GetFileNameWithoutExtension(fullPath), fullPath, Guid.Empty,
            [],
            [],
            []);
    }

    public SolutionProject(Package package, Project vsProject)
        : this(package)
    {
        VSProject = vsProject;
    }

    public Project VSProject { get; set; }

    public Guid Id => VSProject.Guid;

    public ProjectType Type { get; set; }

    public PlatformType Platform { get; set; }

    // The msbuild property behind ContainsAssetTypes.
    public const string ContainsAssetTypesProperty = "StrideContainsAssetTypes";

    // The msbuild properties/items behind PackageContainer.AssetNamespace and the using declarations.
    public const string AssetNamespaceProperty = "StrideAssetNamespace";
    public const string AssetNamespaceUsingItem = "StrideAssetNamespaceUsing";

    // Editor/asset-compiler loadability, from the msbuild StrideContainsAssetTypes property (null = use default below).
    public bool? ContainsAssetTypes { get; set; }

    // A companion project of a kind or toolkit this host does not take (an Editor project outside the editor, a view
    // project of another toolkit): its assembly is not loaded.
    public bool IsSkippedByThisHost { get; set; }

    // The frameworks the project builds (TargetFrameworks, else TargetFramework); null before its evaluation.
    public string? TargetFrameworks { get; set; }

    // A companion project (StridePackageKind: Assets or Editor), which a host loads by definition.
    public bool IsCompanionProject { get; set; }

    // The default of ContainsAssetTypes, as Stride.AssetBuildManifest.targets sets it for a consumer: a companion, or a
    // library with a plain netX.0 build. An executable or a Windows-only library opts in.
    public bool ContainsAssetTypesDefault => IsCompanionProject
        || (Type == ProjectType.Library && (TargetFrameworks is null || TargetFrameworks.Split(';', StringSplitOptions.TrimEntries).Any(VSProjectHelper.IsPlainTargetFramework)));

    // Load the built assembly for type resolution (scripts, serialization, inheritable asset types) when
    // explicitly flagged, otherwise by default.
    public bool ShouldLoadAssemblyInEditor => !IsSkippedByThisHost && (ContainsAssetTypes ?? ContainsAssetTypesDefault);

    public bool IsImplicitProject { get; set; }

    // The versions the completed upgrades moved this project to, by the name of their upgrader: the session writes their
    // records when it saves the project
    internal Dictionary<string, string> UpgradedVersions { get; } = [];

    // The projects this project references, as the dependency phase found them: it is not upgraded when one of them failed
    internal List<SolutionProject> ReferencedProjects { get; } = [];

    // The project's last restore reported errors (its project.assets.json): a package it references may be missing
    // from its flattened dependencies
    public bool HasRestoreErrors { get; set; }

    public bool TrackDirectDependencies { get; set; }

    public string Name => VSProject.Name;

    public string TargetPath { get; set; }

    public string AssemblyProcessorSerializationHashFile { get; set; }

    public UFile FullPath => VSProject.FullPath;

    private void DirectDependencies_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Ignore collection being filled during dependency resolution
        if (Package.State < PackageState.DependenciesReady)
            return;

        var projectFile = FullPath;
        var msbuildProject = VSProjectHelper.LoadProject(projectFile.ToOSPath());
        var isProjectDirty = false;

        if (e.OldItems?.Count > 0)
        {
            foreach (DependencyRange dependency in e.OldItems)
            {
                switch (dependency.Type)
                {
                    case DependencyType.Package:
                        {
                            var matchingReferences = msbuildProject.GetItems("PackageReference").Where(packageReference => packageReference.EvaluatedInclude == dependency.Name && packageReference.GetMetadataValue("Version") == dependency.VersionRange.ToString()).ToList();
                            isProjectDirty = matchingReferences.Count > 0;
                            msbuildProject.RemoveItems(matchingReferences);
                            break;
                        }
                    case DependencyType.Project:
                        {
                            var matchingReferences = msbuildProject.GetItems("ProjectReference").Where(projectReference => (UFile)projectReference.EvaluatedInclude == ((UFile)dependency.MSBuildProject).MakeRelative(projectFile.GetFullDirectory())).ToList();
                            isProjectDirty = matchingReferences.Count > 0;
                            msbuildProject.RemoveItems(matchingReferences);
                            break;
                        }
                }
            }
        }

        if (e.NewItems?.Count > 0)
        {
            foreach (DependencyRange dependency in e.NewItems)
            {
                switch (dependency.Type)
                {
                    case DependencyType.Package:
                        msbuildProject.AddItem("PackageReference", dependency.Name, [new KeyValuePair<string, string>("Version", dependency.VersionRange.ToString())])
                            // Make sure Version is a XML attribute rather than a XML child.
                            .ForEach(packageReference => packageReference.Metadata.ForEach(metadata => metadata.Xml.ExpressedAsAttribute = true));
                        isProjectDirty = true;
                        break;
                    case DependencyType.Project:
                        msbuildProject.AddItem("ProjectReference", ((UFile)dependency.MSBuildProject).MakeRelative(projectFile.GetFullDirectory()).ToOSPath());
                        isProjectDirty = true;
                        break;
                }
            }
        }

        if (isProjectDirty)
            msbuildProject.Save();

        msbuildProject.ProjectCollection.UnloadAllProjects();
        msbuildProject.ProjectCollection.Dispose();
    }

    protected override void SavePackage()
    {
        // Check if our project is still implicit one
        // Note: we only allow transition from implicit to explicit (otherwise we would have to delete file, etc.)
        if (IsImplicitProject && Package.IsDirty && !Package.IsImplicitProject)
            IsImplicitProject = false;

        if (!IsImplicitProject)
            base.SavePackage();
    }

    public override string ToString() => $"Project: {Name}";
}

public sealed class ProjectCollection : ObservableCollection<PackageContainer>;

/// <summary>
/// A session for editing a package.
/// </summary>
public sealed partial class PackageSession : IDisposable, IAssetFinder
{
    /// <summary>
    /// The visual studio version property used for newly created project solution files
    /// </summary>
    public static readonly Version DefaultVisualStudioVersion = new("16.0.0.0");

    internal static readonly string SolutionHeader =
        """
        Microsoft Visual Studio Solution File, Format Version 12.00
        # Visual Studio 16
        VisualStudioVersion = {0}
        MinimumVisualStudioVersion = {0}
        """.ToFormat(DefaultVisualStudioVersion);

    private readonly Dictionary<Package, List<PendingPackageUpgrade>> pendingPackageUpgradesPerPackage = [];
    private readonly ConstraintProvider constraintProvider = new();
    private readonly PackageCollection packages;
    private readonly Dictionary<Package, Package> packagesCopy;
    private readonly HashSet<UFile> filesDeletedOutside = [];
    private readonly object dependenciesLock = new();
    private SolutionProject currentProject;
    private AssetDependencyManager dependencies;
    private AssetSourceTracker sourceTracker;
    // The answer for every package not asked yet, once one answer was given for all: Upgrade, DoNotUpgrade or UpgradeFromReferences
    private PackageUpgradeRequestedAnswer? answerForAllPackages;
    private readonly Dictionary<Package, PackageUpgradeRequestedAnswer> packageUpgradeAnswers = [];
    // Whether each package may be upgraded as far as an earlier upgrade kept unfinished goes
    private readonly Dictionary<Package, bool> unfinishedUpgradeAnswers = [];
    // A retry makes the backup of the upgrade it continues the session's: a save meanwhile would back up its files there
    private readonly Lock retryLock = new();
    public event DirtyFlagChangedDelegate<AssetItem> AssetDirtyChanged;
    private TaskCompletionSource<int> saveCompletion;

    internal Solution VSSolution;

    /// <summary>
    /// Initializes a new instance of the <see cref="PackageSession"/> class.
    /// </summary>
    public PackageSession()
    {
        VSSolution = new Solution();
        VSSolution.Headers.Add(SolutionHeader);

        Projects = [];
        Projects.CollectionChanged += ProjectsCollectionChanged;

        packages = [];
        packagesCopy = [];
        AssemblyContainer = new AssemblyContainer();
        packages.CollectionChanged += PackagesCollectionChanged;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PackageSession"/> class.
    /// </summary>
    public PackageSession(Package package) : this()
    {
        Projects.Add(new StandalonePackage(package));
    }

    public bool IsDirty { get; set; }

    /// <summary>
    /// Gets the packages referenced by the solution.
    /// </summary>
    /// <value>The packages.</value>
    public IReadOnlyPackageCollection Packages => packages;

    /// <summary>
    /// The projects referenced by the solution.
    /// </summary>
    public ProjectCollection Projects { get; }

    /// <summary>
    /// Namespaces the loaded projects bring into scope (using semantics): their assets also resolve by bare URL.
    /// </summary>
    public HashSet<string> AssetNamespaceUsings { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The build manifest files this session was loaded from, empty for other load paths.
    /// </summary>
    public IReadOnlyCollection<string> LoadedBuildManifests { get; internal set; } = [];

    /// <summary>
    /// Gets the user packages (excluding system packages).
    /// </summary>
    /// <value>The user packages.</value>
    public IEnumerable<Package> LocalPackages => Packages.Where(package => !package.IsReadOnly);

    /// <summary>
    /// Gets a task that completes when the session is finished saving.
    /// </summary>
    public Task SaveCompletion => saveCompletion?.Task ?? Task.CompletedTask;

    /// <summary>
    /// Sets whether the file of a removed asset was deleted outside this session. A save does not delete such a file, as it may have come back.
    /// </summary>
    public void SetFileDeletedOutside(UFile filePath, bool deletedOutside)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        if (deletedOutside)
            filesDeletedOutside.Add(filePath);
        else
            filesDeletedOutside.Remove(filePath);
    }

    /// <summary>
    /// Gets or sets the solution path (sln) in case the session was loaded from a solution.
    /// </summary>
    /// <value>The solution path.</value>
    public UFile SolutionPath
    {
        get => VSSolution.FullPath;
        set => VSSolution.FullPath = value;
    }

    // A session opened from a .csproj or a .sdpkg has an empty SolutionPath, not a null one.
    private bool HasSolution => !string.IsNullOrEmpty(VSSolution.FullPath);

    public AssemblyContainer AssemblyContainer { get; }

    /// <summary>
    /// The copy-on-write backup armed for an in-place upgrade (see <see cref="PackageLoadParameters.BackupBeforeUpgrade"/>),
    /// or <c>null</c> when no backup is requested. The upgrade write points call <see cref="UpgradeBackup.Snapshot"/>
    /// on it before overwriting a file.
    /// </summary>
    public UpgradeBackup? UpgradeBackup { get; private set; }

    /// <summary>
    /// What the revert of an unfinished upgrade answered during the load did (see <see cref="UnfinishedUpgradeAnswer.Revert"/>),
    /// or <c>null</c>: the session holds files that are no longer there, and must be loaded again.
    /// </summary>
    public UpgradeRevert? RevertedUnfinishedUpgrade { get; private set; }

    /// <summary>
    /// What the upgrades of the session did to each project: the steps of each upgrader with their status. Empty when no
    /// project was upgraded.
    /// </summary>
    public UpgradeReport UpgradeReport { get; } = new();

    // Why the source-code migration pre-pass stops the upgrade of a project before anything is written, by project, or of
    // every project when it could not tell which
    private readonly Dictionary<SolutionProject, string> stoppedUpgrades = [];
    private string? stoppedSessionUpgrade;

    // The packages whose upgrade failed or was stopped, and those not upgraded by choice (refused, or held by an unfinished
    // upgrade): the projects that reference them are not upgraded
    private readonly HashSet<Package> failedUpgrades = [];
    private readonly HashSet<Package> refusedUpgrades = [];

    // The projects whose references raised by hand were put back to the version of their record during this load, with that
    // version and the project file as it was (see PutBackReferencesRaisedByHand)
    private readonly Dictionary<SolutionProject, (PackageUpgrader Upgrader, PackageVersion From, string ProjectText)> referencesPutBack = [];

    // Returns true when the upgrade of a project can't go on. When it was stopped by the source-code migration pre-pass, or a
    // project it references failed its upgrade, the package fails its upgrade too, and the report of each of its upgraders says
    // why. When a project it references is not upgraded by choice, it is not upgraded either, as if refused: nothing failed.
    private bool IsUpgradeStopped(SolutionProject project, IEnumerable<PendingPackageUpgrade> pendingPackageUpgrades, ILogger log)
    {
        var reason = stoppedSessionUpgrade ?? stoppedUpgrades.GetValueOrDefault(project);
        if (reason is null && project.ReferencedProjects.FirstOrDefault(x => failedUpgrades.Contains(x.Package)) is { } failedReference)
            reason = $"the project it references, [{failedReference.Name}], could not be upgraded";
        if (reason is null && project.ReferencedProjects.FirstOrDefault(x => refusedUpgrades.Contains(x.Package)) is { } refusedReference)
        {
            log.Warning($"[{project.Name}] is not upgraded: the project it references, [{refusedReference.Name}], is not upgraded.");
            refusedUpgrades.Add(project.Package);
            return true;
        }
        if (reason is null)
            return false;

        log.Error($"The upgrade of [{project.Name}] is stopped: {reason}.");
        foreach (var pending in pendingPackageUpgrades)
            ReportOf(this, project.Package, pending)?.AddFailure(ContinueTitle, reason);
        failedUpgrades.Add(project.Package);
        return true;
    }

    // The report of an upgrader on the project of a package, added when its upgrade starts; null for a package without project
    private static UpgraderReport? ReportOf(PackageSession session, Package package, PendingPackageUpgrade pending)
        => package.Container is SolutionProject { FullPath: { } path } && pending.Dependency.Version?.MinVersion is { } fromVersion
            ? session.UpgradeReport.GetOrAdd(path, pending.PackageUpgrader, fromVersion)
            : null;

    // The dependency phase already processed this package without making its dependencies ready: its upgrade failed, was
    // stopped or was refused. A later load of the missing references must not upgrade any part of it.
    private bool IsUpgradeEnded(Package package) => pendingPackageUpgradesPerPackage.ContainsKey(package) && package.State < PackageState.DependenciesReady;

    /// <summary>
    /// The targeted visual studio version (if specified by the loaded package)
    /// </summary>
    public Version? VisualStudioVersion { get; set; }

    /// <summary>
    /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
    /// </summary>
    public void Dispose()
    {
        dependencies?.Dispose();
        sourceTracker?.Dispose();

        // Everything this session's container loaded: the packages' assemblies and the dependencies they pulled in
        // (the host's own are shared, never in the container)
        var loadedAssemblies = AssemblyContainer.LoadedAssemblies.Select(x => x.Assembly).ToList();
        for (int index = loadedAssemblies.Count - 1; index >= 0; index--)
        {
            var assembly = loadedAssemblies[index];

            // Unregisters assemblies that have been registered in Package.Load => Package.LoadAssemblyReferencesForPackage
            AssemblyRegistry.Unregister(assembly);

            // Unload binary serialization
            DataSerializerFactory.UnregisterSerializationAssembly(assembly);

            // Unload assembly
            AssemblyContainer.UnloadAssembly(assembly);
        }
    }

    /// <summary>
    /// Gets a value indicating whether this instance has dependency manager.
    /// </summary>
    /// <value><c>true</c> if this instance has dependency manager; otherwise, <c>false</c>.</value>
    public bool HasDependencyManager
    {
        get
        {
            lock (dependenciesLock)
            {
                return dependencies is not null;
            }
        }
    }

    /// <summary>
    /// Gets or sets the selected current package.
    /// </summary>
    /// <value>The selected current package.</value>
    /// <exception cref="System.InvalidOperationException">Expecting a package that is already registered in this session</exception>
    public SolutionProject CurrentProject
    {
        get
        {
            return currentProject;
        }
        set
        {
            if (value is not null)
            {
                if (!Projects.Contains(value))
                {
                    throw new InvalidOperationException("Expecting a package that is already registered in this session");
                }
            }
            currentProject = value;
        }
    }

    /// <summary>
    /// Whether loads into this session bring the editor companion packages (<see cref="Package.CompanionPackages"/>).
    /// A load whose parameters ask for them sets it, so later loads with default parameters get them too.
    /// </summary>
    public bool LoadEditorPackages { get; set; }

    /// <summary>
    /// The UI toolkit of the editor this session serves (Wpf or Avalonia): the Editor companions written for another toolkit are
    /// not loaded. Null for a host with no views (the asset compiler) and for a load that names none.
    /// </summary>
    public string? EditorToolkit { get; set; }

    /// <summary>
    /// The check that each assembly of a package passes before it loads into this session (the editor's plugin version
    /// check), or null to load them all. A load whose parameters give one sets it, so later loads with default parameters
    /// use it too.
    /// </summary>
    [Experimental("STREXP002")]
    public IAssemblyLoadCheck? AssemblyLoadCheck { get; set; }

    /// <summary>
    /// Decides which <see cref="PackageKind.Editor"/> companions this session loads (the editor's switched-off plugins and safe
    /// mode), or null to load them all. A load whose parameters give one sets it, so later loads with default parameters use it too.
    /// </summary>
    [Experimental("STREXP002")]
    public ICompanionPackageFilter? CompanionPackageFilter { get; set; }

    /// <summary>
    /// Companion packages that the host adds to this session besides those its packages declare (the editor's extensions), or
    /// null for none. A load whose parameters give one sets it, so later loads with default parameters use it too.
    /// </summary>
    [Experimental("STREXP002")]
    public ICompanionPackageSource? CompanionPackageSource { get; set; }

    /// <summary>
    /// The companions <see cref="CompanionPackageSource"/> gave this session, read at its first load with editor packages; null
    /// before that, or without a source.
    /// </summary>
    [Experimental("STREXP002")]
    public IReadOnlyList<CompanionPackage>? SourceCompanionPackages { get; private set; }

    /// <summary>
    /// The names of the companions of <see cref="SourceCompanionPackages"/> that this session loaded (restored or found),
    /// whatever their state after that.
    /// </summary>
    [Experimental("STREXP002")]
    public IReadOnlyCollection<string> LoadedSourceCompanionPackages => loadedSourceCompanions;

    /// <summary>
    /// Gets the packages referenced by the current package.
    /// </summary>
    /// <returns>IEnumerable&lt;Package&gt;.</returns>
    public IEnumerable<Package> GetPackagesFromCurrent()
    {
        if (CurrentProject.Package is null)
        {
            yield return CurrentProject.Package;
        }

        foreach (var dependency in CurrentProject.FlattenedDependencies)
        {
            var loadedPackage = packages.Find(dependency);
            // In case the package is not found (when working with session not fully loaded/resolved with all deps)
            if (loadedPackage is null)
            {
                yield return loadedPackage;
            }
        }
    }

    /// <summary>
    /// Gets the dependency manager.
    /// </summary>
    /// <value>AssetDependencyManager.</value>
    public AssetDependencyManager DependencyManager
    {
        get
        {
            lock (dependenciesLock)
            {
                return dependencies ??= new AssetDependencyManager(this);
            }
        }
    }

    public AssetSourceTracker SourceTracker
    {
        get
        {
            lock (dependenciesLock)
            {
                return sourceTracker ??= new AssetSourceTracker(this);
            }
        }
    }

    /// <summary>
    /// Adds an existing package to the current session.
    /// </summary>
    /// <param name="projectPath">The project or package path.</param>
    /// <param name="logger">The session result.</param>
    /// <param name="loadParametersArg">The load parameters argument.</param>
    /// <exception cref="ArgumentNullException">packagePath</exception>
    /// <exception cref="ArgumentException">Invalid relative path. Expecting an absolute package path;packagePath</exception>
    /// <exception cref="FileNotFoundException">Unable to find package</exception>
    public PackageContainer AddExistingProject(UFile projectPath, ILogger logger, PackageLoadParameters? loadParametersArg = null)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        ArgumentNullException.ThrowIfNull(logger);
        if (!projectPath.IsAbsolute) throw new ArgumentException("Invalid relative path. Expecting an absolute project path", nameof(projectPath));
        if (!File.Exists(projectPath)) throw new FileNotFoundException("Unable to find project", projectPath);

        var loadParameters = loadParametersArg ?? PackageLoadParameters.Default();
        AssemblyLoadCheck ??= loadParameters.AssemblyLoadCheck;
        CompanionPackageFilter ??= loadParameters.CompanionPackageFilter;
        CompanionPackageSource ??= loadParameters.CompanionPackageSource;

        Package package;
        PackageContainer project;
        try
        {
            // Enable reference analysis caching during loading
            AssetReferenceAnalysis.EnableCaching = true;

            project = LoadProject(logger, projectPath.ToOSPath(), loadParametersArg);
            Projects.Add(project);

            package = project.Package;

            // Load all missing references/dependencies
            LoadMissingDependencies(logger, loadParameters);

            // Process everything except current one (it needs different load parameters)
            var dependencyLoadParameters = loadParameters.Clone();
            dependencyLoadParameters.GenerateNewAssetIds = false;
            LoadMissingAssets(logger, Packages.Where(x => x != package).ToList(), dependencyLoadParameters);

            LoadMissingAssets(logger, [package], loadParameters);
            PublishUpgradeReports(logger, loadParameters);

            // Run analysis after
            // TODO CSPROJ=XKPKG
            //foreach (var packageToAdd in packagesLoaded)
            //{
            //    var analysis = new PackageAnalysis(packageToAdd, GetPackageAnalysisParametersForLoad());
            //    analysis.Run(logger);
            //}
        }
        finally
        {
            // Disable reference analysis caching after loading
            AssetReferenceAnalysis.EnableCaching = false;
        }
        return project;
    }

    /// <summary>
    /// Adds an existing package to the current session and runs the package analysis before adding it.
    /// </summary>
    /// <param name="package">The package to add</param>
    /// <param name="logger">The logger</param>
    public void AddExistingPackage(Package package, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(logger);

        if (Packages.Contains(package))
        {
            return;
        }

        // Preset the session on the package to allow the session to look for existing asset
        packages.Add(package);

        // Run analysis after
        var analysis = new PackageAnalysis(package, GetPackageAnalysisParametersForLoad());
        analysis.Run(logger);
    }

    /// <inheritdoc />
    /// <remarks>Looks for the asset amongst all the packages of this session.</remarks>
    public AssetItem? FindAsset(AssetId assetId)
    {
        return Packages.Select(p => p.Assets.Find(assetId)).NotNull().FirstOrDefault();
    }

    /// <inheritdoc />
    /// <remarks>Looks for the asset amongst all the packages of this session.</remarks>
    public AssetItem? FindAsset(UFile location)
    {
        return Packages.Select(p => p.Assets.Find(location)).NotNull().FirstOrDefault();
    }

    /// <inheritdoc />
    /// <remarks>Looks for the asset amongst all the packages of this session.</remarks>
    public AssetItem? FindAssetFromProxyObject(object? proxyObject)
    {
        var reference = AttachedReferenceManager.GetAttachedReference(proxyObject);
        return reference is not null ? (FindAsset(reference.Id) ?? FindAsset(reference.Url)) : null;
    }

    private PackageContainer LoadProject(ILogger log, string filePath, PackageLoadParameters? loadParameters = null)
    {
        var project = Package.LoadProject(log, filePath);

        // Upgrade from 3.0: figure out if this was the package project
        var vsProject = VSSolution.Projects.FirstOrDefault(x => x.FullPath == filePath);
        var vsPackage = vsProject?.GetParentProject(VSSolution);
        if (vsPackage is not null && PackageSessionHelper.IsPackage(vsPackage, out var packagePathRelative))
        {
            var packagePath = Path.Combine(Path.GetDirectoryName(VSSolution.FullPath), packagePathRelative);
            if (File.Exists(packagePath))
            {
                var packageProject = Package.LoadProject(log, packagePath);
                if ((packageProject as SolutionProject)?.FullPath == new UFile(filePath))
                {
                    project = packageProject;
                    PackageSessionHelper.RemovePackageSections(vsPackage);
                }
            }
        }

        var package = project.Package;

        // If the package doesn't have a meta name, fix it here (This is supposed to be done in the above disabled analysis - but we still need to do it!)
        if (string.IsNullOrWhiteSpace(package.Meta.Name) && package.FullPath is not null)
        {
            package.Meta.Name = package.FullPath.GetFileNameWithoutExtension();
            package.IsDirty = true;
        }

        // Package has been loaded, register it in constraints so that we force each subsequent loads to use this one (or fails if version doesn't match)
        if (package.Meta.Version is not null)
        {
            constraintProvider.AddConstraint(package.Meta.Name, new PackageVersionRange(package.Meta.Version));
        }

        return project;
    }

    /// <summary>
    /// Loads a package from specified file path.
    /// </summary>
    /// <param name="filePath">The file path to a package file.</param>
    /// <param name="sessionResult">The session result.</param>
    /// <param name="loadParameters">The load parameters.</param>
    /// <exception cref="ArgumentNullException">filePath</exception>
    /// <exception cref="ArgumentException">File [{0}] must exist.ToFormat(filePath);filePath</exception>
    public static void Load(string filePath, PackageSessionResult sessionResult, PackageLoadParameters? loadParameters = null)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(sessionResult);

        // Make sure with have valid parameters
        loadParameters ??= PackageLoadParameters.Default();

        // Make sure to use a full path.
        filePath = FileUtility.GetAbsolutePath(filePath);

        if (!File.Exists(filePath)) throw new ArgumentException($"File [{filePath}] must exist", nameof(filePath));

        try
        {
            // Enable reference analysis caching during loading
            AssetReferenceAnalysis.EnableCaching = true;

            using var profile = Profiler.Begin(PackageSessionProfilingKeys.Loading);
            sessionResult.Clear();
            sessionResult.Progress("Loading..", 0, 1);

            // The assemblies of the projects load with them, so the session needs the check from the start
            var session = new PackageSession { AssemblyLoadCheck = loadParameters.AssemblyLoadCheck, CompanionPackageFilter = loadParameters.CompanionPackageFilter, CompanionPackageSource = loadParameters.CompanionPackageSource };
            // Kept from the dependency phase to the asset listing of this load only: the projects may change after
            session.loadProjectFiles = new(StringComparer.OrdinalIgnoreCase);

            var cancelToken = loadParameters.CancelToken;
            SolutionProject? firstProject = null;

            // If we have a solution, load all packages
            if (Solution.IsSolutionFile(filePath))
            {
                // The session should save back its changes to the solution
                var solution = session.VSSolution = Solution.FromFile(filePath);

                // Keep header
                var versionHeader = solution.Properties.FirstOrDefault(x => x.Name == "VisualStudioVersion");
                if (versionHeader is not null && Version.TryParse(versionHeader.Value, out var version))
                    session.VisualStudioVersion = version;
                else
                    session.VisualStudioVersion = null;

                // Note: using ToList() because upgrade from old package system might change Projects list
                foreach (var vsProject in solution.Projects.ToList())
                {
                    if (vsProject.TypeGuid == KnownProjectTypeGuid.CSharp || vsProject.TypeGuid == KnownProjectTypeGuid.CSharpLegacy)
                    {
                        var project = (SolutionProject)session.LoadProject(sessionResult, vsProject.FullPath, loadParameters);
                        project.VSProject = vsProject;
                        session.Projects.Add(project);

                        firstProject ??= project;

                        // Output the session only if there is no cancellation
                        if (cancelToken.HasValue && cancelToken.Value.IsCancellationRequested)
                        {
                            return;
                        }
                    }
                }

                session.LoadMissingDependencies(sessionResult, loadParameters);
            }
            else if (SupportedProgrammingLanguages.IsProjectExtensionSupported(Path.GetExtension(filePath).ToLowerInvariant())
                || Path.GetExtension(filePath).Equals(Package.PackageFileExtension, StringComparison.InvariantCultureIgnoreCase))
            {
                var project = session.LoadProject(sessionResult, filePath, loadParameters);
                session.Projects.Add(project);
                firstProject = project as SolutionProject;
            }
            else
            {
                var supportedExtensions = SupportedProgrammingLanguages.Languages
                    .Select(lang => lang.Extension)
                    .ToArray();

                sessionResult.Error($"Unsupported file extension (only {string.Join(", ", Solution.SolutionExtensions)}, {string.Join(", ", supportedExtensions)} and .sdpkg are supported)");
                return;
            }

            session.CompleteLoad(sessionResult, loadParameters, firstProject);
        }
        finally
        {
            // Disable reference analysis caching after loading
            AssetReferenceAnalysis.EnableCaching = false;
        }
    }

    /// <summary>
    /// Loads the package of a project that references no package and no other project, without the NuGet restore and the
    /// MSBuild evaluation of the project: what they give for such a project is stated instead.
    /// </summary>
    /// <remarks>
    /// The session is the one <see cref="Load(string, PackageSessionResult, PackageLoadParameters?)"/> gives for a project
    /// that has no reference and declares that it holds no asset types, as the projects that tests write: the rest of the
    /// load (the package, its assets and their analysis) is the same.
    /// </remarks>
    /// <param name="packagePath">The path of the package, next to its project.</param>
    /// <param name="projectType">The type of the project.</param>
    /// <param name="sessionResult">The session result.</param>
    /// <param name="loadParameters">The load parameters.</param>
    /// <param name="platform">
    /// The platform of an executable, as its <c>StridePlatform</c> property declares it; the load reads it for an executable only.
    /// </param>
    /// <param name="projectFiles">
    /// The files the project lists (its <c>Compile</c>, <c>None</c> and <c>AdditionalFiles</c> items), relative to the project
    /// or absolute: its project assets (.cs scripts, .sdsl, .sdfx) are the ones of a registered type, as when the load lists them.
    /// </param>
    /// <exception cref="ArgumentException">The package does not exist, or has no project next to it.</exception>
    public static void LoadWithoutMSBuild(string packagePath, ProjectType projectType, PackageSessionResult sessionResult, PackageLoadParameters? loadParameters = null,
        PlatformType platform = PlatformType.Shared, IEnumerable<UFile>? projectFiles = null)
    {
        ArgumentNullException.ThrowIfNull(packagePath);
        ArgumentNullException.ThrowIfNull(sessionResult);

        loadParameters ??= PackageLoadParameters.Default();
        packagePath = FileUtility.GetAbsolutePath(packagePath)!;
        if (!File.Exists(packagePath)) throw new ArgumentException($"File [{packagePath}] must exist", nameof(packagePath));

        try
        {
            AssetReferenceAnalysis.EnableCaching = true;
            sessionResult.Clear();
            sessionResult.Progress("Loading..", 0, 1);

            var session = new PackageSession();
            if (session.LoadProject(sessionResult, packagePath, loadParameters) is not SolutionProject project)
                throw new ArgumentException($"Package [{packagePath}] has no project next to it", nameof(packagePath));
            session.Projects.Add(project);

            // What the evaluation of the project and the restore give: no dependency, no asset type
            project.Type = projectType;
            if (projectType == ProjectType.Executable)
                project.Platform = platform;
            project.ContainsAssetTypes = false;
            project.Package.RootNamespace = project.FullPath.GetFileNameWithoutExtension();
            project.Package.PrecomputedProjectAssets = ListProjectAssets(project, projectFiles ?? []);
            project.Package.State = PackageState.DependenciesReady;

            session.CompleteLoad(sessionResult, loadParameters, project);
        }
        finally
        {
            AssetReferenceAnalysis.EnableCaching = false;
        }
    }

    // The project assets among the files of a project, as Package.ReadProjectFiles and FindAssetsInProject list them from its items
    private static List<PackageLoadingAssetFile> ListProjectAssets(SolutionProject project, IEnumerable<UFile> projectFiles)
    {
        var projectDirectory = new UDirectory(project.FullPath.GetFullDirectory());
        var files = projectFiles
            .Select(x => UPath.Combine(projectDirectory, x))
            // A file outside the project is linked under its name
            .Select(x => (FilePath: x, Link: !projectDirectory.Contains(x) ? new UFile(x.GetFileName()) : null))
            .Distinct()
            .ToList();
        return new Package.ProjectFiles(project.Package.RootNamespace, files).GetAssets()
            .Select(x => new PackageLoadingAssetFile(x.FilePath, projectDirectory) { Link = x.Link })
            .ToList();
    }

    // The end of a load once the session has its projects: their references and assets, then the analysis of the session
    private void CompleteLoad(PackageSessionResult sessionResult, PackageLoadParameters loadParameters, SolutionProject? firstProject)
    {
        var cancelToken = loadParameters.CancelToken;

        // Load all missing references/dependencies
        LoadMissingReferences(sessionResult, loadParameters);
        loadProjectFiles = null;

        // Fix relative references
        var analysis = new PackageSessionAnalysis(this, GetPackageAnalysisParametersForLoad());
        var analysisResults = analysis.Run();
        analysisResults.CopyTo(sessionResult);

        // Run custom package session analysis
        foreach (var type in AssetRegistry.GetPackageSessionAnalysisTypes())
        {
            var pkgAnalysis = (PackageSessionAnalysisBase)Activator.CreateInstance(type)!;
            pkgAnalysis.Session = this;
            var results = pkgAnalysis.Run();
            results.CopyTo(sessionResult);
        }

        // Output the session only if there is no cancellation
        if (!cancelToken.HasValue || !cancelToken.Value.IsCancellationRequested)
        {
            sessionResult.Session = this;

            // Defer the initialization of the dependency manager
            //session.DependencyManager.InitializeDeferred();
        }

        // Setup the current package when loading it
        if (firstProject is not null)
            CurrentProject = firstProject;

        // The session is not dirty when loading it
        IsDirty = false;
    }

    /// <summary>
    /// Loads a package from specified file path.
    /// </summary>
    /// <param name="filePath">The file path to a package file.</param>
    /// <param name="loadParameters">The load parameters.</param>
    /// <returns>A package.</returns>
    /// <exception cref="ArgumentNullException">filePath</exception>
    public static PackageSessionResult Load(string filePath, PackageLoadParameters? loadParameters = null)
    {
        var result = new PackageSessionResult();
        Load(filePath, result, loadParameters);
        return result;
    }

    /// <summary>
    /// Make sure packages have their dependencies and assets loaded.
    /// </summary>
    /// <param name="log">The log.</param>
    /// <param name="loadParameters">The load parameters.</param>
    public void LoadMissingReferences(ILogger log, PackageLoadParameters? loadParameters = null)
    {
        LoadMissingDependencies(log, loadParameters);
        LoadMissingAssets(log, [.. Packages], loadParameters);
        PublishUpgradeReports(log, loadParameters);
    }

    // Ends the upgrade of the projects this load upgraded when a step of a whole project failed, as the front-end answers.
    // Then logs what the upgrade did, the steps one line each (verbose when all are done). The upgrade-report.md of the
    // projects (see UpgradeReportWriter.FindOwner) gets the upgrade when it left something to do by hand, or when the file is
    // already there; the report of a reverted upgrade goes in the backup folder instead, with the files it explains.
    // upgrade-report.md is not in the backup: putting the files back keeps it.
    private void PublishUpgradeReports(ILogger log, PackageLoadParameters? loadParameters)
    {
        var time = DateTime.Now;
        EndFailedUpgrades(loadParameters, log);
        // As the upgrade left the files so far, for a revert to tell which changed since; the save of the session records the rest
        UpgradeBackup?.RecordState();

        var published = UpgradeReport.Projects.Where(x => !x.IsPublished).ToList();
        foreach (var project in published)
        {
            project.IsPublished = true;
            // A retry that backed up in the backup of its own upgrade named it already
            project.BackupFolder ??= UpgradeBackup?.FolderPath;

            var hasLeftovers = HasLeftovers(project);
            log.Info($"{project.ProjectFullPath.GetFileName()}: {UpgradeReportWriter.FormatSummary(project)}");
            foreach (var line in UpgradeReportWriter.FormatStepLines(project))
            {
                if (hasLeftovers)
                    log.Info(line);
                else
                    log.Verbose(line);
            }
        }

        foreach (var group in published.Where(x => x.Outcome != UpgradeOutcome.Reverted).GroupBy(x => UpgradeReportWriter.FindOwner(x.ProjectFullPath.ToOSPath()), StringComparer.OrdinalIgnoreCase))
        {
            var reportPath = UpgradeReportWriter.GetPath(group.Key);
            try
            {
                var existingText = File.Exists(reportPath) ? File.ReadAllText(reportPath) : null;
                var hasLeftovers = group.Any(HasLeftovers);
                if (!hasLeftovers && existingText is null)
                    continue;
                File.WriteAllText(reportPath, UpgradeReportWriter.AddUpgrade(existingText, group.Key, [.. group], time));
                if (hasLeftovers)
                    log.Warning($"The upgrade of [{Path.GetFileName(group.Key)}] left items to do by hand: see [{reportPath}].");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Error($"Could not write the upgrade report [{reportPath}]", ex);
            }
        }

        var reverted = published.Where(x => x.Outcome == UpgradeOutcome.Reverted).ToList();
        if (reverted.Count == 0 || UpgradeBackup is null)
            return;
        var inputPath = HasSolution ? SolutionPath.ToOSPath() : reverted[0].ProjectFullPath.ToOSPath();
        try
        {
            var revertedReportPath = UpgradeBackup.WriteFile(UpgradeReportWriter.FileName, UpgradeReportWriter.FormatUpgrade(reverted, inputPath, time));
            log.Warning($"The upgrade is reverted: see why in [{revertedReportPath}].");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Error("Could not write the report of the reverted upgrade in the backup folder", ex);
        }

        static bool HasLeftovers(ProjectUpgradeReport project) => project.HasLeftovers || project.Outcome != UpgradeOutcome.Completed;
    }

    // The title of the item of a revert that could not put every file back, which the projects record as unfinished
    private const string PutFilesBackTitle = "Put the files back as they were";

    // The title of the failure of a project whose upgrade is stopped before it starts: a reason, not an item to do
    private const string ContinueTitle = "Continue the upgrade";

    // A solution stays on one version: when a step of a whole project failed, the upgrade of the session ends as one. Revert (the
    // default) puts back every file the upgrade changed, in every project; keep (also without a backup to put them back from)
    // leaves the files as the upgrade left them, and each failed project that changed records the steps it left. Nothing of a
    // failed or reverted upgrade that is still in memory is saved.
    private void EndFailedUpgrades(PackageLoadParameters? loadParameters, ILogger log)
    {
        var failed = UpgradeReport.Projects
            .Where(x => !x.IsPublished && x.Outcome == UpgradeOutcome.Completed)
            .Select(report => (Report: report, Project: ProjectOf(report)))
            .Where(x => x.Project is not null && failedUpgrades.Contains(x.Project.Package))
            .Select(x => (x.Report, Project: x.Project!))
            .ToList();
        if (failed.Count == 0)
            return;
        foreach (var (_, project) in failed)
            ForgetUpgradeChanges(project.Package);

        // The projects an earlier load upgraded, such as before a project was added, keep their upgrade, which the session holds:
        // the backup still has their files until the session is saved
        var earlier = UpgradeReport.Projects.Where(x => x.IsPublished).Select(ProjectOf).OfType<SolutionProject>().ToList();
        bool IsOfThisLoad(string path) => !earlier.Any(project => IsFileOf(project, path));

        // Without a backup, a project changed when a step ran or changed a file
        var changed = failed.Where(x => UpgradeBackup?.HasChanges(path => IsFileOf(x.Project, path))
            ?? x.Report.Upgraders.SelectMany(upgrader => upgrader.Steps).Any(step => step.ChangedFiles.Count > 0 || step.Status is UpgradeStepStatus.Done or UpgradeStepStatus.Partial)).ToList();
        if (!(UpgradeBackup?.HasChanges(IsOfThisLoad) ?? changed.Count > 0))
            return;

        var names = string.Join(", ", failed.Select(x => $"[{x.Project.Name}]"));
        var answer = UpgradeBackup is null ? PackageUpgradeFailedAnswer.Keep : loadParameters?.PackageUpgradeFailed?.Invoke(failed.Select(x => x.Report).ToList()) ?? PackageUpgradeFailedAnswer.Revert;
        if (answer == PackageUpgradeFailedAnswer.Keep)
        {
            // A project stopped by a project it references changed nothing, but its steps are left: they run on a retry, as the
            // projects it references are no longer upgraded
            var stopped = failed.Where(x => x.Report.Upgraders.SelectMany(upgrader => upgrader.Steps).Any(step => step.Id is null && step.Title == ContinueTitle));
            foreach (var (report, project) in changed.Union(stopped))
            {
                // A part of the upgrade that is not a declared step is named by its title
                RecordUnfinished(project, report, x => x.ToVersion!, x => x.Steps.Where(step => step.Status is UpgradeStepStatus.Failed or UpgradeStepStatus.NotRun && step.Title != ContinueTitle).Select(step => step.Id ?? step.Title), UpgradeBackup?.FolderPath, log);
                report.Outcome = UpgradeOutcome.Kept;
            }
            log.Warning(UpgradeBackup is null
                ? $"The upgrade of {names} failed, and there is no backup to put the files back from: they are kept as the upgrade left them. Finish the items left by hand, or restore the files from version control, then mark the upgrade as finished."
                : $"The upgrade of {names} failed, and the files are kept as the upgrade left them: finish the items left by hand, then mark the upgrade as finished.");
            return;
        }

        var upgraded = UpgradeReport.Projects.Where(x => !x.IsPublished && x.Upgraders.Any(upgrader => upgrader.ToVersion is not null)).ToList();
        foreach (var report in upgraded)
        {
            if (ProjectOf(report) is { } project)
            {
                ForgetUpgradeChanges(project.Package);
                project.UpgradedVersions.Clear();
            }
            report.Outcome = UpgradeOutcome.Reverted;
        }

        var notBack = UpgradeBackup!.Restore(IsOfThisLoad);
        if (notBack.Count == 0)
        {
            log.Warning($"The upgrade of {names} failed: every file the upgrade changed, in every project, is put back as it was. Fix the errors above and upgrade again.");
            return;
        }

        // The projects are between two versions: no upgrade runs on them before the user put the files back and says so
        foreach (var report in upgraded)
        {
            var directory = report.ProjectFullPath.GetFullDirectory().ToOSPath();
            report.Upgraders.FirstOrDefault()?.AddFailure(PutFilesBackTitle, $"{notBack.Count} file(s) could not be put back: {string.Join(", ", notBack.Select(x => Path.GetRelativePath(directory, x)))}. Their copies are under {UpgradeBackup.FolderPath}.");
            if (ProjectOf(report) is { } project)
                RecordUnfinished(project, report, x => x.FromVersion, _ => [PutFilesBackTitle], UpgradeBackup.FolderPath, log);
            report.Outcome = UpgradeOutcome.PartlyReverted;
        }
        log.Error($"The upgrade of {names} failed, and {notBack.Count} of the files it changed could not be put back as they were: copy them from [{UpgradeBackup.FolderPath}], then mark the upgrade as finished.");

        SolutionProject? ProjectOf(ProjectUpgradeReport report) => Projects.OfType<SolutionProject>().FirstOrDefault(x => x.FullPath == report.ProjectFullPath);
    }

    // Whether a file is under the folder of the project, and not under the folder of another project of the session in it
    private bool IsFileOf(SolutionProject project, string path)
    {
        var directory = project.FullPath.GetFullDirectory().ToOSPath();
        return IsUnder(path, directory) && !Projects.OfType<SolutionProject>()
            .Where(x => x != project && x.FullPath is not null)
            .Select(x => x.FullPath.GetFullDirectory().ToOSPath())
            .Any(other => IsUnder(other, directory) && IsUnder(path, other));

        static bool IsUnder(string path, string directory)
            => path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // Records in the project each upgrader of the report at a version, with the steps it left to finish by hand and the backup
    // that puts the files back
    private void RecordUnfinished(SolutionProject project, ProjectUpgradeReport report, Func<UpgraderReport, PackageVersion> version, Func<UpgraderReport, IEnumerable<string>> unfinished, string? backupFolder, ILogger log)
    {
        foreach (var upgrader in report.Upgraders.Where(x => x.ToVersion is not null))
        {
            try
            {
                VSProjectHelper.SetUpgradeRecord(project.FullPath.ToOSPath(), upgrader.Name, version(upgrader).ToString(), UpgradeBackup, unfinished(upgrader).ToList(), backupFolder);
            }
            catch (Exception ex)
            {
                log.Error($"Could not record in [{project.FullPath.GetFileName()}] that the [{upgrader.Name}] upgrade is unfinished", ex);
            }
        }
    }

    // The upgrade of the package stopped: what it changed in memory is not saved
    private static void ForgetUpgradeChanges(Package package)
    {
        package.IsDirty = false;
        foreach (var asset in package.Assets)
            asset.IsDirty = false;
        package.Assets.IsDirty = false;
    }

    // The full paths of the projects the solution file lists, or none when it can't be read
    private static HashSet<string> ReadSolutionProjects(string solutionPath, ILogger log)
    {
        try
        {
            return Stride.Core.Solutions.Solution.FromFile(solutionPath).Projects
                .Where(x => !string.IsNullOrEmpty(x.FullPath))
                .Select(x => Path.GetFullPath(x.FullPath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            log.Warning($"Unable to read the projects of the solution [{solutionPath}]", ex);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    // Constructs the copy-on-write upgrade backup the first time an upgrade-enabled load runs, mirroring the
    // solution directory (with no solution, the project's directory, or the package's for a bare .sdpkg).
    private void ArmUpgradeBackup(PackageLoadParameters loadParameters, ILogger log)
    {
        if (!loadParameters.BackupBeforeUpgrade || UpgradeBackup is not null)
            return;

        var root = HasSolution
            ? Path.GetDirectoryName(SolutionPath.ToOSPath())
            : Projects.Select(x => x is SolutionProject project ? project.FullPath : x.Package.FullPath)
                .Where(x => x is not null)
                .Select(x => Path.GetDirectoryName(x.ToOSPath()))
                .FirstOrDefault();
        if (!string.IsNullOrEmpty(root))
            UpgradeBackup = new UpgradeBackup(root, DateTime.Now, log);
    }

    /// <summary>
    /// Disarms the upgrade backup so subsequent saves no longer snapshot files, once it recorded the state the upgrade left them in
    /// (see <see cref="UpgradeBackup.RecordState"/>). <see cref="Save"/> does this
    /// automatically after persisting an upgrade; a front-end also calls it for a clean load where no save runs.
    /// </summary>
    public void DisarmUpgradeBackup()
    {
        UpgradeBackup?.RecordState();
        UpgradeBackup = null;
    }

    // Asks the front-end at most once per package whether to upgrade it. Every upgrade step (source migration,
    // project references, assets) goes through here, so nothing is written before the user has answered.
    private PackageUpgradeRequestedAnswer RequestPackageUpgrade(Package package, IList<PendingPackageUpgrade> pendingPackageUpgrades, PackageLoadParameters loadParameters, ILogger log)
    {
        // A cancelled load asks nothing more and upgrades nothing more: its session is dropped
        if (loadParameters.CancelToken is { IsCancellationRequested: true })
            return PackageUpgradeRequestedAnswer.DoNotUpgrade;
        if (!ContinueUnfinishedUpgrade(package, upgradePending: true, loadParameters, log))
            return PackageUpgradeRequestedAnswer.DoNotUpgrade;

        // An answer given earlier holds also for a later load without the question (the load of the missing references)
        if (GivenAnswer(package) is { } given)
            return given;
        if (loadParameters.PackageUpgradeRequested is null)
            return PackageUpgradeRequestedAnswer.Upgrade;

        var answer = loadParameters.PackageUpgradeRequested(package, pendingPackageUpgrades);
        packageUpgradeAnswers[package] = answer;
        answerForAllPackages = answer switch
        {
            PackageUpgradeRequestedAnswer.UpgradeAll => PackageUpgradeRequestedAnswer.Upgrade,
            PackageUpgradeRequestedAnswer.DoNotUpgradeAny => PackageUpgradeRequestedAnswer.DoNotUpgrade,
            PackageUpgradeRequestedAnswer.UpgradeAllFromReferences => PackageUpgradeRequestedAnswer.UpgradeFromReferences,
            _ => null,
        };

        // The callback may have opted out of the backup (e.g. the GameStudio dialog's checkbox).
        if (!loadParameters.BackupBeforeUpgrade)
            DisarmUpgradeBackup();

        return answer;
    }

    // The answer given for the package, else for every package not asked yet, or null when none was. Once a revert put back the
    // files the session read, no package is upgraded.
    private PackageUpgradeRequestedAnswer? GivenAnswer(Package package)
        => RevertedUnfinishedUpgrade is not null ? PackageUpgradeRequestedAnswer.DoNotUpgrade
            : packageUpgradeAnswers.TryGetValue(package, out var answer) ? answer
            : answerForAllPackages;

    // Whether the user chose to upgrade the package from the versions its references were raised to by hand, not from its
    // upgrade record
    private bool UpgradesFromReferences(Package package)
        => GivenAnswer(package) is PackageUpgradeRequestedAnswer.UpgradeFromReferences or PackageUpgradeRequestedAnswer.UpgradeAllFromReferences;

    // Whether the package may be upgraded, as far as an earlier upgrade kept unfinished goes: none is recorded, or its steps run
    // again until none is left, or it is marked as finished. The front-end is asked only when an upgrade of the package is
    // pending, which the unfinished upgrade stops; otherwise its steps run again only when the load parameters ask for it, and the
    // project loads as it is. Once per package. Once a revert put back the files the session read, no package is upgraded.
    private bool ContinueUnfinishedUpgrade(Package package, bool upgradePending, PackageLoadParameters loadParameters, ILogger log)
    {
        if (unfinishedUpgradeAnswers.TryGetValue(package, out var mayUpgrade))
            return mayUpgrade;
        if (RevertedUnfinishedUpgrade is not null)
            return unfinishedUpgradeAnswers[package] = false;
        if (package.Container is not SolutionProject { FullPath: { } projectPath } project || !File.Exists(projectPath.ToOSPath()))
            return unfinishedUpgradeAnswers[package] = true;

        var unfinished = VSProjectHelper.GetUnfinishedUpgrades(LoadOrGetCachedProject(projectPath.ToOSPath(), loadParameters));
        if (unfinished.Count == 0)
            return unfinishedUpgradeAnswers[package] = true;

        var steps = DescribeUnfinishedSteps(unfinished);
        var items = string.Join(", ", unfinished.SelectMany(x => x.Steps));
        var backup = unfinished.Select(x => x.Backup).FirstOrDefault(x => x is not null && UpgradeBackup.CanOpen(x));
        var answer = loadParameters.RetryUnfinishedUpgrades ? UnfinishedUpgradeAnswer.Retry
            : upgradePending ? loadParameters.UnfinishedUpgradeFound?.Invoke(package, steps, backup) ?? UnfinishedUpgradeAnswer.Leave
            : UnfinishedUpgradeAnswer.Leave;
        if (answer == UnfinishedUpgradeAnswer.Revert && backup is null)
        {
            log.Error($"The last upgrade of [{project.Name}] names no backup on this computer to put its files back from: restore them from version control, or finish its items by hand and mark it as finished.");
            answer = UnfinishedUpgradeAnswer.Leave;
        }
        if (answer == UnfinishedUpgradeAnswer.Revert)
        {
            RevertedUnfinishedUpgrade = RevertUpgrades(unfinished.Select(x => x.Backup).OfType<string>(), log);
            ClearCachedProject(projectPath.ToOSPath());
            return unfinishedUpgradeAnswers[package] = false;
        }

        if (answer == UnfinishedUpgradeAnswer.MarkFinished)
        {
            ArmUpgradeBackup(loadParameters, log);
            MarkUpgradesFinished([projectPath.ToOSPath()], log, UpgradeBackup);
            ClearCachedProject(projectPath.ToOSPath());
            return unfinishedUpgradeAnswers[package] = true;
        }

        if (answer == UnfinishedUpgradeAnswer.Retry)
        {
            // The retry backs up in the backup of the upgrade it continues, which its record and its report keep naming. The rest
            // of the load backs up there too, unless the backup of the session already has the files of another upgrade.
            var sessionBackup = UpgradeBackup;
            var kept = OpenKeptBackup(unfinished, log);
            var retryOnly = kept is not null && kept != sessionBackup && sessionBackup?.HasChanges(_ => true) == true;
            UpgradeBackup = kept ?? UpgradeBackup;
            ArmUpgradeBackup(loadParameters, log);
            var retry = RetryUnfinished(project, unfinished, log);
            if (retryOnly)
            {
                kept!.RecordState();
                if (UpgradeReport.Projects.FirstOrDefault(x => x.ProjectFullPath == project.FullPath) is { } report)
                    report.BackupFolder = kept.FolderPath;
                UpgradeBackup = sessionBackup;
            }
            ClearCachedProject(projectPath.ToOSPath());
            if (retry.StepsLeft.Count == 0)
                return unfinishedUpgradeAnswers[package] = true;
        }
        else
        {
            log.Info($"The last upgrade of [{project.Name}] is unfinished, with {items} to finish by hand.");
        }

        // Without an upgrade to stop, the project loads as it is: the front-end shows that the upgrade is unfinished
        if (upgradePending)
            log.Error($"The upgrade of [{project.Name}] doesn't run: its last upgrade is unfinished. Run its steps again ('stride upgrade --retry', Retry in Game Studio), or mark it as finished once they are done by hand, then upgrade again.");
        return unfinishedUpgradeAnswers[package] = false;
    }

    /// <summary>
    /// Runs again the project steps that the unfinished upgrades of <paramref name="projects"/> left (see
    /// <see cref="PackageUpgrader.RetrySteps"/>), records the steps still left, and publishes the report of the retry: in the
    /// log, and in the <see cref="UpgradeReportWriter.FileName"/> of the projects when steps are still left.
    /// </summary>
    /// <param name="projects">Projects of the session.</param>
    /// <param name="log">The log.</param>
    /// <returns>What the retry did to each project, in their order; nothing for a project without an unfinished upgrade.</returns>
    public IReadOnlyList<UnfinishedUpgradeRetry> RetryUnfinishedUpgrades(IReadOnlyList<SolutionProject> projects, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(log);

        // Only for the retry: the later saves of the session are not part of the upgrade, and wait for it to end
        using var retryScope = retryLock.EnterScope();
        var sessionBackup = UpgradeBackup;
        try
        {
            var unfinished = projects.Select(project => project.FullPath is not null && File.Exists(project.FullPath.ToOSPath())
                ? VSProjectHelper.GetUnfinishedUpgrades(project.FullPath.ToOSPath())
                : null).ToList();
            var retries = new UnfinishedUpgradeRetry[projects.Count];
            // The projects of one upgrade back up in its backup, which their report names; the projects of another upgrade in its own
            foreach (var upgrade in Enumerable.Range(0, projects.Count).GroupBy(i => unfinished[i]?.Select(x => x.Backup).OfType<string>().FirstOrDefault(), StringComparer.OrdinalIgnoreCase))
            {
                UpgradeBackup = sessionBackup;
                foreach (var i in upgrade)
                {
                    if (unfinished[i] is not { } projectUnfinished)
                    {
                        retries[i] = new UnfinishedUpgradeRetry([], false);
                        continue;
                    }
                    UpgradeBackup = OpenKeptBackup(projectUnfinished, log) ?? UpgradeBackup;
                    retries[i] = RetryUnfinished(projects[i], projectUnfinished, log);
                }
                PublishUpgradeReports(log, null);
            }
            return retries;
        }
        finally
        {
            UpgradeBackup = sessionBackup;
        }
    }

    /// <summary>
    /// Puts back as they were before the last upgrade every file that it and its retries changed, in every project of the
    /// solution, from the backup folders its records name (see <see cref="PackageUpgrader.BackupMetadata"/>): the project files
    /// then record their versions before the upgrade, which a load of the session upgrades again. Each backup first keeps the
    /// files as they are now (see <see cref="UpgradeBackup.KeepCurrentFiles"/>), so that nothing is lost. The
    /// <see cref="UpgradeReportWriter.FileName"/> of the projects whose files a backup holds gets the revert, when the file is
    /// there or files are left to put back by hand.
    /// </summary>
    /// <param name="backupFolders">The backup folders, as <see cref="VSProjectHelper.GetUpgradeRecords"/> reads them.</param>
    /// <param name="log">The log.</param>
    /// <returns>What the revert did.</returns>
    public static UpgradeRevert RevertUpgrades(IEnumerable<string> backupFolders, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(backupFolders);
        ArgumentNullException.ThrowIfNull(log);
        var time = DateTime.Now;
        var folders = backupFolders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var notBack = new List<string>();
        var kept = new List<string>();
        var changed = new List<string>();
        // The revert of each project whose file a backup holds, for its report
        var projects = new Dictionary<string, ProjectRevert>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            if (UpgradeBackup.Open(folder, log) is not { } backup)
            {
                log.Error($"The backup [{folder}] lists no files: the files of the upgrade can't be put back from it.");
                notBack.Add(folder);
                continue;
            }

            var projectReverts = new List<(string Directory, ProjectRevert Revert)>();
            foreach (var projectPath in backup.GetFiles().Where(x => x.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
            {
                if (!projects.TryGetValue(projectPath, out var entry))
                    projects[projectPath] = entry = new ProjectRevert(ReadRecordVersions(projectPath));
                entry.Folders.Add(folder);
                projectReverts.Add((Path.GetDirectoryName(projectPath)! + Path.DirectorySeparatorChar, entry));
            }
            var changedSinceUpgrade = backup.GetChangedFiles();
            string? keptIn;
            try
            {
                keptIn = backup.KeepCurrentFiles();
                if (keptIn is not null)
                {
                    kept.Add(keptIn);
                    projectReverts.ForEach(x => x.Revert.Kept.Add(keptIn));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Error($"The files as they are now could not be kept in [{folder}]: none is put back from it.", e);
                notBack.Add(folder);
                projectReverts.ForEach(x => x.Revert.NotBack.Add(folder));
                continue;
            }
            var failed = backup.Restore(_ => true);
            notBack.AddRange(failed);
            projectReverts.ForEach(x => x.Revert.NotBack.AddRange(failed));

            // A change of the user that the revert replaced: in the report of its project, or of every project outside them
            foreach (var file in changedSinceUpgrade.Except(failed, StringComparer.OrdinalIgnoreCase))
            {
                log.Warning($"[{file}] changed since the upgrade: these changes are now only in [{keptIn}].");
                changed.Add(file);
                var owners = projectReverts.Where(x => file.StartsWith(x.Directory, StringComparison.OrdinalIgnoreCase)).ToList();
                (owners.Count > 0 ? owners : projectReverts).ForEach(x => x.Revert.Changed.Add(file));
            }
        }

        var names = string.Join(", ", folders.Select(x => $"[{x}]"));
        if (notBack.Count == 0)
            log.Info($"Every file the last upgrade changed is put back as it was, from {names}: open the projects again to upgrade them.");
        else
            log.Error($"{notBack.Count} of the files the last upgrade changed could not be put back as they were: copy them from {names}, then open the projects again.");
        if (kept.Count > 0)
            log.Info($"The files as they were before the revert are kept in {string.Join(", ", kept.Select(x => $"[{x}]"))}.");

        foreach (var group in projects.GroupBy(x => UpgradeReportWriter.FindOwner(x.Key), StringComparer.OrdinalIgnoreCase))
        {
            var reportPath = UpgradeReportWriter.GetPath(group.Key);
            try
            {
                var existingText = File.Exists(reportPath) ? File.ReadAllText(reportPath) : null;
                if (existingText is null && group.All(x => x.Value.NotBack.Count == 0 && x.Value.Changed.Count == 0))
                    continue;
                var versions = group.SelectMany(x =>
                {
                    var after = ReadRecordVersions(x.Key);
                    return x.Value.VersionsBefore
                        .Where(y => after.GetValueOrDefault(y.Key) != y.Value)
                        .Select(y => new RevertedVersion(y.Key, y.Value, after.GetValueOrDefault(y.Key)));
                }).ToList();
                var revert = new UpgradeRevert(Merge(x => x.Folders), Merge(x => x.NotBack), Merge(x => x.Kept), Merge(x => x.Changed));
                File.WriteAllText(reportPath, UpgradeReportWriter.AddRevert(existingText, group.Key, [.. group.Select(x => Path.GetFileNameWithoutExtension(x.Key))], revert, versions, time));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Error($"Could not write the upgrade report [{reportPath}]", ex);
            }

            List<string> Merge(Func<ProjectRevert, List<string>> paths) => [.. group.SelectMany(x => paths(x.Value)).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        return new UpgradeRevert(folders, notBack, kept, changed);

        // The versions are for the report only: none for a project MSBuild can't evaluate
        static IReadOnlyDictionary<string, string> ReadRecordVersions(string projectPath)
        {
            try
            {
                return File.Exists(projectPath) ? VSProjectHelper.GetUpgradeRecordVersions(projectPath) : new Dictionary<string, string>();
            }
            catch (Exception e) when (e is Microsoft.Build.Exceptions.InvalidProjectFileException or IOException or UnauthorizedAccessException)
            {
                return new Dictionary<string, string>();
            }
        }
    }

    // What the revert of the last upgrade did to a project whose file a backup holds, for its report
    private sealed record ProjectRevert(IReadOnlyDictionary<string, string> VersionsBefore)
    {
        public List<string> Folders { get; } = [];
        public List<string> NotBack { get; } = [];
        public List<string> Kept { get; } = [];
        public List<string> Changed { get; } = [];
    }

    /// <summary>
    /// Marks the unfinished upgrades of these projects as finished, the steps they left being done by hand (see
    /// <see cref="VSProjectHelper.MarkUpgradesFinished"/>), and adds it to the <see cref="UpgradeReportWriter.FileName"/> of
    /// the projects when the file is there.
    /// </summary>
    /// <param name="projectPaths">The project files.</param>
    /// <param name="log">The log, which also gets the projects that could not be marked.</param>
    /// <param name="backup">The upgrade backup, which gets the project files before they are written; <c>null</c> for none.</param>
    /// <returns>The number of projects that had an unfinished upgrade.</returns>
    public static int MarkUpgradesFinished(IEnumerable<string> projectPaths, ILogger log, UpgradeBackup? backup = null)
    {
        ArgumentNullException.ThrowIfNull(projectPaths);
        ArgumentNullException.ThrowIfNull(log);
        var marked = new List<(string ProjectPath, IReadOnlyList<string> Steps)>();
        foreach (var projectPath in projectPaths.Select(Path.GetFullPath))
        {
            var name = Path.GetFileNameWithoutExtension(projectPath);
            try
            {
                var steps = VSProjectHelper.MarkUpgradesFinished(projectPath, backup).SelectMany(x => x.Steps).ToList();
                if (steps.Count == 0)
                    continue;
                log.Info($"The last upgrade of [{name}] is marked as finished: it had left {string.Join(", ", steps)} to finish by hand.");
                marked.Add((projectPath, steps));
            }
            catch (Exception e) when (e is Microsoft.Build.Exceptions.InvalidProjectFileException or IOException or UnauthorizedAccessException)
            {
                log.Error($"Could not mark the upgrade of [{name}] as finished: {e.Message}", e);
            }
        }

        var time = DateTime.Now;
        foreach (var group in marked.GroupBy(x => UpgradeReportWriter.FindOwner(x.ProjectPath), StringComparer.OrdinalIgnoreCase))
        {
            var reportPath = UpgradeReportWriter.GetPath(group.Key);
            try
            {
                if (File.Exists(reportPath))
                    File.WriteAllText(reportPath, UpgradeReportWriter.AddMarkedFinished(File.ReadAllText(reportPath), group.Key, [.. group.Select(x => (Path.GetFileNameWithoutExtension(x.ProjectPath), x.Steps))], time));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Error($"Could not write the upgrade report [{reportPath}]", ex);
            }
        }
        return marked.Count;
    }

    // The backup of the unfinished upgrade a retry continues, which gets the files the retry changes so that a revert puts them
    // back as they were before that upgrade: the backup of the session when it is that one; null when none can be opened
    private UpgradeBackup? OpenKeptBackup(IReadOnlyList<UnfinishedUpgrade> unfinished, ILogger log)
    {
        var folders = unfinished.Select(x => x.Backup).OfType<string>().ToList();
        if (UpgradeBackup is { } current && folders.Contains(current.FolderPath, StringComparer.OrdinalIgnoreCase))
            return current;
        return folders.Select(x => UpgradeBackup.Open(x, log)).FirstOrDefault(x => x is not null);
    }

    // Runs again the project steps of each unfinished upgrade, and records the steps each still leaves, with the backup of the
    // upgrade while the retry backs up in it
    private UnfinishedUpgradeRetry RetryUnfinished(SolutionProject project, IReadOnlyList<UnfinishedUpgrade> unfinished, ILogger log)
    {
        var projectPath = project.FullPath;
        var left = new List<UpgradeStepInfo>();
        var changedProject = false;
        foreach (var record in unfinished)
        {
            var upgrader = AssetRegistry.GetPackageUpgraderByName(record.Upgrader);
            if (upgrader is null || !PackageVersion.TryParse(record.Version, out var version))
            {
                left.AddRange(DescribeSteps(upgrader, record.Steps));
                continue;
            }

            var report = UpgradeReport.AddRetry(projectPath, upgrader, version, record.Steps);
            upgrader.RetrySteps(this, project, report, log);
            changedProject |= report.Steps.Any(x => x.ChangedFiles.Count > 0);
            var recordLeft = report.Steps.Where(x => x.Status != UpgradeStepStatus.Done).Select(x => x.Id ?? x.Title).ToList();
            left.AddRange(DescribeSteps(upgrader, recordLeft));
            try
            {
                var backupFolder = record.Backup is not null && string.Equals(record.Backup, UpgradeBackup?.FolderPath, StringComparison.OrdinalIgnoreCase) ? record.Backup : null;
                VSProjectHelper.SetUpgradeRecord(projectPath.ToOSPath(), record.Upgrader, record.Version, UpgradeBackup, recordLeft, backupFolder);
            }
            catch (Exception ex)
            {
                log.Error($"Could not record in [{projectPath.GetFileName()}] the steps the [{record.Upgrader}] upgrade still leaves", ex);
            }
        }

        if (left.Count == 0)
            log.Info($"The steps the last upgrade of [{project.Name}] left are done: the upgrade is finished.");
        else
            log.Warning($"The last upgrade of [{project.Name}] still leaves {string.Join(", ", left.Select(x => x.Id.Length > 0 ? x.Id : x.Title))} to finish by hand: mark it as finished once they are done.");
        return new UnfinishedUpgradeRetry(left, changedProject);
    }

    /// <summary>
    /// The steps that unfinished upgrades left, as their upgraders declare them, with whether a retry runs them (see
    /// <see cref="UpgradeStepInfo.CanRetry"/>).
    /// </summary>
    /// <param name="unfinished">The unfinished upgrades, as <see cref="VSProjectHelper.GetUnfinishedUpgrades"/> reads them.</param>
    /// <returns>
    /// The steps; a step its upgrader no longer declares, or whose upgrader isn't loaded, has only its ID, and a part of the
    /// upgrade that is not a step has only its title.
    /// </returns>
    public static IReadOnlyList<UpgradeStepInfo> DescribeUnfinishedSteps(IEnumerable<UnfinishedUpgrade> unfinished)
    {
        ArgumentNullException.ThrowIfNull(unfinished);
        return unfinished.SelectMany(x => DescribeSteps(AssetRegistry.GetPackageUpgraderByName(x.Upgrader), x.Steps)).ToList();
    }

    // The steps of the upgrader with these IDs, as it declares them, and whether a retry runs them; a step it no longer
    // declares, or an upgrader that isn't loaded, gives only its ID, and a part of the upgrade that isn't a step only its title
    private static IEnumerable<UpgradeStepInfo> DescribeSteps(PackageUpgrader? upgrader, IEnumerable<string> ids)
    {
        var steps = upgrader?.GetUpgradeSteps(new PackageVersion("0.0.0")).ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase) ?? [];
        return ids.Select(id => (steps.GetValueOrDefault(id) ?? (UpgradeStepInfo.IsStepId(id) ? new UpgradeStepInfo(id, "", null) : new UpgradeStepInfo("", id, null)))
            with { CanRetry = UpgradeStepInfo.IsStepId(id) && upgrader?.CanRetryStep(id) == true });
    }

    /// <summary>
    /// Make sure packages have their dependencies loaded.
    /// </summary>
    /// <param name="log">The log.</param>
    /// <param name="loadParametersArg">The load parameters argument.</param>
    public void LoadMissingDependencies(ILogger log, PackageLoadParameters? loadParametersArg = null)
    {
        var loadParameters = loadParametersArg ?? PackageLoadParameters.Default();
        AssemblyLoadCheck ??= loadParameters.AssemblyLoadCheck;
        CompanionPackageFilter ??= loadParameters.CompanionPackageFilter;
        CompanionPackageSource ??= loadParameters.CompanionPackageSource;

        var cancelToken = loadParameters.CancelToken;

        // Arm the copy-on-write backup once, before any upgrade write point runs. Copy-on-write keeps this
        // safe to arm eagerly: the backup folder is only created if an upgrade actually overwrites a file.
        ArmUpgradeBackup(loadParameters, log);

        try
        {
            // Restore the whole solution once up front (one project-graph evaluation) instead of one
            // restore per project; without a solution file, restore its projects up front the same way. The code
            // upgrade detection then evaluates each project after its restore, and the asset listing reuses that
            // evaluation. The per-project restore in PreLoadPackageDependencies then only runs as a fallback (a
            // failed restore, or a project whose references an upgrade rewrote). Skip when no project needs loading
            // (this is called again after everything is already DependenciesReady).
            dependenciesRestoredUpFront = false;
            unrestoredProjects.Clear();
            var projectsToLoad = Projects.OfType<SolutionProject>().Where(x => x.Package.State < PackageState.DependenciesReady).ToList();
            // A new session names its solution before its first save writes the file: until then, the restore and the
            // source-code migration go by project
            var solutionOnDisk = HasSolution && File.Exists(SolutionPath.ToOSPath());
            if (projectsToLoad.Count > 0 && loadParameters.AutoCompileProjects && solutionOnDisk)
            {
                try
                {
                    log.Verbose($"Restore NuGet packages for {SolutionPath.GetFileName()}...");
                    VSProjectHelper.RestoreNugetPackages(log, SolutionPath.ToOSPath(), loadParameters.AllowUpgradeDowngradeRestore).GetAwaiter().GetResult();
                    dependenciesRestoredUpFront = true;
                }
                catch (InvalidOperationException)
                {
                    log.Warning($"Unable to restore NuGet packages for solution [{SolutionPath}]: see the errors above.");
                }
                catch (Exception ex)
                {
                    log.Warning($"Unable to restore NuGet packages for solution [{SolutionPath}]", ex);
                }

                // A project added to the session since the solution file was saved, or one the solution restore skipped (a
                // solution without build configurations, as Game Studio 4.0 to 4.4 wrote them, restores none): restore it alone
                if (dependenciesRestoredUpFront)
                {
                    var listedProjects = ReadSolutionProjects(SolutionPath.ToOSPath(), log);
                    foreach (var project in projectsToLoad.Where(x => x.FullPath is not null && (!listedProjects.Contains(x.FullPath.ToOSPath()) || IsRestoreOutputMissing(x))))
                        RestoreUpFront(project);
                }
            }
            else if (projectsToLoad.Count > 0 && loadParameters.AutoCompileProjects && !solutionOnDisk)
            {
                dependenciesRestoredUpFront = true;
                foreach (var project in projectsToLoad)
                    RestoreUpFront(project);
            }

            // A project of the .NET SDK without its assets file; a project that can't be evaluated is left to its load to report
            bool IsRestoreOutputMissing(SolutionProject project)
            {
                if (project.FullPath is null || !File.Exists(project.FullPath.ToOSPath()))
                    return false;
                try
                {
                    var assetsFile = LoadOrGetCachedProject(project.FullPath.ToOSPath(), loadParameters).GetPropertyValue("ProjectAssetsFile");
                    return !string.IsNullOrEmpty(assetsFile) && !File.Exists(assetsFile);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            // A project whose restore failed is restored again when its dependencies load, and its source code isn't migrated
            void RestoreUpFront(SolutionProject project)
            {
                if (project.FullPath is null || !File.Exists(project.FullPath.ToOSPath()))
                    return;
                // An evaluation before the restore lacks the files the restore writes
                ClearCachedProject(project.FullPath.ToOSPath());
                try
                {
                    log.Verbose($"Restore NuGet packages for {project.Name}...");
                    VSProjectHelper.RestoreNugetPackages(log, project.FullPath.ToOSPath(), loadParameters.AllowUpgradeDowngradeRestore).GetAwaiter().GetResult();
                }
                catch (InvalidOperationException)
                {
                    log.Warning($"Unable to restore NuGet packages for project [{project.FullPath}]: see the errors above.");
                    unrestoredProjects.Add(project);
                }
                catch (Exception ex)
                {
                    log.Warning($"Unable to restore NuGet packages for project [{project.FullPath}]", ex);
                    unrestoredProjects.Add(project);
                }
            }

            // References raised by hand go back to the version of the record, and restore there, so that the code pass below migrates
            // their code against the packages it was written for. Where these packages can't be restored, the project goes back to
            // its references raised by hand, and its upgrade runs without these code steps.
            if (dependenciesRestoredUpFront)
            {
                foreach (var project in PutBackReferencesRaisedByHand(projectsToLoad, loadParameters, log))
                {
                    unrestoredProjects.Remove(project);
                    RestoreUpFront(project);
                    var reason = unrestoredProjects.Contains(project) ? "its packages at that version can't be restored"
                        : FindSubstitutedRestore(project, referencesPutBack[project].Upgrader, loadParameters);
                    if (reason is null)
                        continue;
                    var from = UndoReferencesPutBack(project);
                    log.Warning($"[{project.Name}] keeps its references raised by hand: {reason}. Its upgrade from [{from}] runs without the code steps between that version and its references, and the upgrade report lists them: fix the code from the build errors.");
                    unrestoredProjects.Remove(project);
                    RestoreUpFront(project);
                }
            }

            // Source-code migration pre-pass: rewrite user .cs against the old closure before refs are bumped. When source
            // migrations apply, it needs a restored solution, or projects without a solution file. When it can't run, the upgrade
            // of the projects it covers, and of the projects that reference them, stops before anything is written (see
            // IsUpgradeStopped).
            if (CodeUpgradeRunner.Instance is { } codeUpgradeRunner)
            {
                List<PendingCodeUpgrade>? pendingCodeUpgrades = null;
                string? stopReason = null;
                try
                {
                    // The detection reads the project files: it needs no restore
                    pendingCodeUpgrades = DetectPendingCodeUpgrades(log, loadParameters);
                    // A load cancelled during the upgrade questions migrates nothing, not even the projects answered before
                    if (cancelToken is { IsCancellationRequested: true })
                        return;

                    // A project that isn't restored, or is restored on newer packages than it names, can't have its source code
                    // migrated: its references don't resolve, or don't have the old symbols the rules look for
                    foreach (var pending in pendingCodeUpgrades.Where(x => codeUpgradeRunner.HasSourceMigrations([x])).ToList())
                    {
                        if (Projects.OfType<SolutionProject>().FirstOrDefault(x => x.FullPath == pending.ProjectFullPath) is not { } project)
                            continue;
                        var reason = unrestoredProjects.Contains(project)
                            ? $"[{project.Name}] isn't restored, so its source code can't be migrated: restore it and upgrade again"
                            : FindSubstitutedRestore(project, pending.Upgrader, loadParameters);
                        if (reason is not null)
                        {
                            stoppedUpgrades[project] = reason;
                            pendingCodeUpgrades.Remove(pending);
                        }
                    }

                    if (pendingCodeUpgrades.Count > 0 && codeUpgradeRunner.HasSourceMigrations(pendingCodeUpgrades))
                    {
                        if (solutionOnDisk && !dependenciesRestoredUpFront)
                            stopReason = $"the solution [{SolutionPath.GetFileName()}] isn't restored, so its source code can't be migrated: restore it and upgrade again";
                        else if (!codeUpgradeRunner.Run(solutionOnDisk ? SolutionPath : null, pendingCodeUpgrades, UpgradeBackup, log))
                            stopReason = "its source code could not be migrated (see the errors above): fix them and upgrade again";
                    }
                }
                catch (NotImplementedException)
                {
                    // A rule whose changes the runner can't write (e.g. an added document) is an
                    // upgrader-authoring error — surface it loudly instead of degrading to a warning.
                    throw;
                }
                catch (Exception ex)
                {
                    log.Error("Source-code migration pre-pass failed.", ex);
                    stopReason = $"the source-code migration failed ({ex.Message}): fix the error and upgrade again";
                }

                if (stopReason is not null && pendingCodeUpgrades is null)
                {
                    // Which projects needed a migration is not known
                    stoppedSessionUpgrade = stopReason;
                }
                else if (stopReason is not null)
                {
                    foreach (var pending in pendingCodeUpgrades!)
                    {
                        if (Projects.OfType<SolutionProject>().FirstOrDefault(x => x.FullPath == pending.ProjectFullPath) is { } project)
                            stoppedUpgrades[project] = stopReason;
                    }
                }
            }

            // A project whose upgrade stopped is left as it was: with its references raised by hand, restored again when it loads
            foreach (var project in referencesPutBack.Keys.Where(x => stoppedSessionUpgrade is not null || stoppedUpgrades.ContainsKey(x)).ToList())
            {
                UndoReferencesPutBack(project);
                unrestoredProjects.Add(project);
            }

            // Note: list can grow as dependencies get loaded
            for (int i = 0; i < Projects.Count; ++i)
            {
                var project = Projects[i];

                // Output the session only if there is no cancellation
                if (cancelToken.HasValue && cancelToken.Value.IsCancellationRequested)
                {
                    return;
                }

                if (project is SolutionProject solutionProject)
                    PreLoadPackageDependencies(log, solutionProject, loadParameters).Wait();
                else if (project.Package.State < PackageState.DependenciesReady) // not handling standalone packages yet
                    project.Package.State = PackageState.DependenciesReady;
            }

            // Companion packages declared by the packages loaded above
            LoadEditorPackages |= loadParameters.LoadEditorPackages;
            EditorToolkit ??= loadParameters.EditorToolkit;
            LoadCompanionPackages(GetRootDirectory(), log, LoadEditorPackages, EditorToolkit);
        }
        finally
        {
            // A cancelled load upgrades nothing: the references put back are raised again
            if (cancelToken is { IsCancellationRequested: true })
            {
                foreach (var project in referencesPutBack.Keys.ToList())
                    UndoReferencesPutBack(project);
            }
            referencesPutBack.Clear();
            dependenciesRestoredUpFront = false;
            unrestoredProjects.Clear();
            // Clean up all cached MSBuild projects
            ClearAllCachedProjects();
        }
    }

    /// <summary>
    /// Make sure packages have their assets loaded.
    /// </summary>
    /// <param name="log">The log.</param>
    /// <param name="packages">The packages to try to load missing assets from.</param>
    /// <param name="loadParametersArg">The load parameters argument.</param>
    public void LoadMissingAssets(ILogger log, IEnumerable<Package> packages, PackageLoadParameters? loadParametersArg = null)
    {
        var loadParameters = loadParametersArg ?? PackageLoadParameters.Default();
        AssemblyLoadCheck ??= loadParameters.AssemblyLoadCheck;
        CompanionPackageFilter ??= loadParameters.CompanionPackageFilter;
        CompanionPackageSource ??= loadParameters.CompanionPackageSource;

        var cancelToken = loadParameters.CancelToken;
        List<AssetLoadingInfo> assetLoadInfos = [];
        // The two listings of a package's files below evaluate its project once: nothing changes the project between
        // them, except an upgrade of the package. During a session load, the dependency phase may have read them already.
        var projectFilesCache = loadProjectFiles ?? new Dictionary<string, Package.ProjectFiles>(StringComparer.OrdinalIgnoreCase);
        // Make a copy of Packages as it can be modified by PreLoadPackageDependencies
        foreach (var package in OrderDependenciesFirst([.. packages]))
        {
            // Output the session only if there is no cancellation
            if (cancelToken.HasValue && cancelToken.Value.IsCancellationRequested)
            {
                return;
            }
            if (TryLoadAssemblies(this, log, package, loadParameters, projectFilesCache, out var assetInfo))
                assetLoadInfos.Add(assetInfo);
        }
        foreach (AssetLoadingInfo assetInfo in assetLoadInfos)
        {
            // Check if the same package exists in the list but with a newer version.
            var newerPackage = packages.FirstOrDefault(p => p.Meta.Name == assetInfo.package.Meta.Name && p.Meta.Version > assetInfo.package.Meta.Version);
            if (newerPackage is not null)
            {
                // Skip loading assets for this package as a newer version exists in the list.
                log.Warning($"Newer version of {assetInfo.package.Meta.Name} is already referenced in another package. Using version {newerPackage.Meta.Version} instead of {assetInfo.package.Meta.Version}");
                continue;
            }

            // Asset types come from every package's assemblies (e.g. a companion package loaded after this one), so
            // list the files again now that all of them are loaded; files already listed keep their upgraded content
            var previousFiles = assetInfo.newLoadParameters.AssetFiles?.ToDictionary(f => f.FilePath.FullPath, StringComparer.OrdinalIgnoreCase);
            var assetFiles = Package.ListAssetFiles(assetInfo.package, true, false, loadParameters.LoadAssetsOfUnknownType, assetInfo.pendingPackageUpgrades.Count == 0 ? projectFilesCache : null);
            if (previousFiles is not null)
            {
                for (var i = 0; i < assetFiles.Count; i++)
                {
                    if (previousFiles.Remove(assetFiles[i].FilePath.FullPath, out var previousFile))
                        assetFiles[i] = previousFile;
                }
                assetFiles.AddRange(previousFiles.Values);
            }
            assetFiles.Sort(PackageLoadingAssetFile.FileSizeComparer.Default);
            assetInfo.newLoadParameters.AssetFiles = assetFiles;

            LoadAssets(assetInfo.session, assetInfo.log, assetInfo.package, assetInfo.loadParameters, assetInfo.pendingPackageUpgrades, assetInfo.newLoadParameters);
        }
    }

    /// <summary>
    /// Saves all packages and assets.
    /// </summary>
    /// <param name="log">The <see cref="LoggerResult"/> in which to report result.</param>
    /// <param name="saveParameters">The parameters for the save operation.</param>
    public void Save(ILogger log, PackageSaveParameters? saveParameters = null)
    {
        //var clock = Stopwatch.StartNew();
        using var retryScope = retryLock.EnterScope();
        var loggerResult = new ForwardingLoggerResult(log);
        using var profile = Profiler.Begin(PackageSessionProfilingKeys.Saving);
        var packagesSaved = false;
        var packagesDirty = false;
        try
        {
            saveCompletion = new TaskCompletionSource<int>();

            saveParameters ??= PackageSaveParameters.Default();
            var assetsOrPackagesToRemove = BuildAssetsOrPackagesToRemove();

            // Compute packages that have been renamed
            // TODO: Disable for now, as not sure if we want to delete a previous package
            //foreach (var package in packagesCopy)
            //{
            //    var newPackage = packages.Find(package.Id);
            //    if (newPackage is not null && package.PackagePath is not null && newPackage.PackagePath != package.PackagePath)
            //    {
            //        assetsOrPackagesToRemove[package.PackagePath] = package;
            //    }
            //}

            // If package are not modified, return immediately
            if (!CheckModifiedPackages() && assetsOrPackagesToRemove.Count == 0)
            {
                return;
            }

            // Copy-on-write backup of the files this save is about to overwrite during an upgrade: the dirty
            // packages and their dirty assets. No-op outside an upgrade (UpgradeBackup is null); copy-once.
            if (UpgradeBackup is { } upgradeBackup)
            {
                foreach (var package in LocalPackages)
                {
                    if (package.IsDirty && package.FullPath is not null)
                        upgradeBackup.Snapshot(package.FullPath.ToOSPath());

                    foreach (var assetItem in package.Assets)
                    {
                        if (assetItem.IsDirty)
                            upgradeBackup.Snapshot(assetItem.FullPath.ToOSPath());
                    }
                }
            }

            // Suspend tracking when saving as we don't want to receive
            // all notification events
            dependencies?.BeginSavingSession();
            sourceTracker?.BeginSavingSession();

            // Return immediately if there is any error
            if (loggerResult.HasErrors)
                return;

            //batch projects
            var vsProjs = new Dictionary<string, Microsoft.Build.Evaluation.Project>();

            // Delete previous files
            foreach (var (assetPath, assetItem) in assetsOrPackagesToRemove)
            {
                try
                {
                    //If we are within a csproj we need to remove the file from there as well
                    var projectFullPath = (assetItem.Package?.Container as SolutionProject)?.FullPath;
                    if (projectFullPath is not null && assetItem.Asset is IProjectAsset)
                    {
                        var projectInclude = assetItem.GetProjectInclude();

                        if (!vsProjs.TryGetValue(projectFullPath, out var project))
                        {
                            project = VSProjectHelper.LoadProject(projectFullPath.ToOSPath());
                            vsProjs.Add(projectFullPath, project);
                        }
                        var projectItem = project.Items.FirstOrDefault(x => (x.ItemType == "Compile" || x.ItemType == "None" || x.ItemType == "AdditionalFiles") && x.EvaluatedInclude == projectInclude);
                        if (projectItem?.IsImported == false)
                        {
                            project.RemoveItem(projectItem);
                        }
                    }

                    if (!filesDeletedOutside.Contains(assetPath))
                    {
                        UpgradeBackup?.Snapshot(assetPath);
                        File.Delete(assetPath);
                    }
                }
                catch (Exception ex)
                {
                    loggerResult.Error(assetItem.Package, assetItem.ToReference(), AssetMessageCode.AssetCannotDelete, ex, assetPath);
                }
            }

            foreach (var project in vsProjs.Values)
            {
                if (project.IsDirty)
                    UpgradeBackup?.Snapshot(project.FullPath);
                project.Save();
                project.ProjectCollection.UnloadAllProjects();
                project.ProjectCollection.Dispose();
            }

            filesDeletedOutside.Clear();

            // Save all dirty assets
            packagesCopy.Clear();
            foreach (var package in LocalPackages)
            {
                // Save the package to disk and all its assets (skip packages filtered out — e.g.
                // template generation must not rewrite pre-existing dependency packages).
                if (saveParameters.PackageFilter?.Invoke(package) != false)
                {
                    package.Container.Save(loggerResult, saveParameters);

                    // The last step of an upgrade, once the package and its assets are saved
                    if (package.Container is SolutionProject { UpgradedVersions.Count: > 0 } project && !package.IsDirty && !package.Assets.IsDirty)
                        SaveUpgradedVersions(project, loggerResult);
                }

                // Check if everything was saved (might not be the case if things are filtered out)
                if (package.IsDirty || package.Assets.IsDirty)
                    packagesDirty = true;

                // Clone the package (but not all assets inside, just the structure)
                var packageClone = package.Clone();
                packagesCopy.Add(package, packageClone);
            }

            packagesSaved = true;
        }
        finally
        {
            sourceTracker?.EndSavingSession();
            dependencies?.EndSavingSession();

            // Once all packages and assets have been saved, we can save the solution (as we need to have fullpath to
            // be setup for the packages). Skip when the session wasn't loaded from a .sln (empty FullPath). The
            // callback snapshots the .sln only when Save actually rewrites it.
            if (packagesSaved && !string.IsNullOrEmpty(VSSolution.FullPath))
            {
                // Mark the host/Windows exec as the startup project so the saved .slnx gets a DefaultStartup
                // (slnx ignores project order, and SolutionPersistence can't model the attribute). ??= so a
                // startup already read from the existing .slnx isn't overridden — it round-trips.
                VSSolution.StartupProjectGuid ??= CurrentProject is { Type: ProjectType.Executable } exec ? exec.Id : null;
                VSSolution.Save(path => UpgradeBackup?.Snapshot(path));
            }
            saveCompletion?.SetResult(0);
            saveCompletion = null;
        }

        //System.Diagnostics.Trace.WriteLine("Elapsed saved: " + clock.ElapsedMilliseconds);
        IsDirty = packagesDirty;

        // The backup (armed only during an upgrade) has done its job for this save; disarm so later saves of
        // this session don't snapshot. Normal saves run with it already null, so this is a no-op.
        DisarmUpgradeBackup();
    }

    // Records in the project the versions its completed upgrades moved it to (see PackageUpgrader.UpgradeRecordItem), with the
    // backup that reverts them when they left items to do by hand
    private void SaveUpgradedVersions(SolutionProject project, ILogger log)
    {
        var backupFolder = UpgradeReport.Projects.FirstOrDefault(x => x.ProjectFullPath == project.FullPath)?.HasLeftovers == true ? UpgradeBackup?.FolderPath : null;
        foreach (var (upgrader, version) in project.UpgradedVersions.ToList())
        {
            try
            {
                VSProjectHelper.SetUpgradeRecord(project.FullPath.ToOSPath(), upgrader, version, UpgradeBackup, backupFolder: backupFolder);
                project.UpgradedVersions.Remove(upgrader);
            }
            catch (Exception ex)
            {
                log.Error($"Could not record in [{project.FullPath.GetFileName()}] that the [{upgrader}] upgrade moved it to version [{version}]", ex);
            }
        }
    }

    private Dictionary<UFile, AssetItem> BuildAssetsOrPackagesToRemove()
    {
        // Grab all previous assets
        var previousAssets = new Dictionary<AssetId, AssetItem>();
        foreach (var assetItem in packagesCopy.SelectMany(package => package.Value.Assets))
        {
            previousAssets[assetItem.Id] = assetItem;
        }

        // Grab all new assets
        var newAssets = new Dictionary<AssetId, AssetItem>();
        foreach (var assetItem in LocalPackages.SelectMany(package => package.Assets))
        {
            newAssets[assetItem.Id] = assetItem;
        }

        // Compute all assets that were removed, keeping a file that another asset now stands for
        var filesInUse = newAssets.Values.Select(x => x.FullPath).ToHashSet();
        var assetsOrPackagesToRemove = new Dictionary<UFile, AssetItem>();
        foreach (var assetIt in previousAssets)
        {
            var asset = assetIt.Value;

            if ((!newAssets.TryGetValue(assetIt.Key, out var newAsset) || newAsset.Location != asset.Location) && !filesInUse.Contains(asset.FullPath))
            {
                assetsOrPackagesToRemove[asset.FullPath] = asset;
            }
        }
        return assetsOrPackagesToRemove;
    }

    /// <summary>
    /// Loads the assembly references that were not loaded before.
    /// </summary>
    /// <param name="log">The log.</param>
    /// <param name="loadParameters">The package loading options, if specified.</param>
    public void UpdateAssemblyReferences(LoggerResult log, PackageLoadParameters? loadParameters = null)
    {
        foreach (var package in LocalPackages)
        {
            package.UpdateAssemblyReferences(log, loadParameters);
        }
    }

    private bool CheckModifiedPackages()
    {
        if (IsDirty)
        {
            return true;
        }

        foreach (var package in LocalPackages)
        {
            if (package.IsDirty || package.Assets.IsDirty)
            {
                return true;
            }
            if (package.Assets.Any(item => item.IsDirty))
            {
                return true;
            }
        }
        return false;
    }

    private void ProjectsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                {
                    if (e.NewItems?[0] is PackageContainer project)
                        RegisterProject(project);
                }
                break;
            case NotifyCollectionChangedAction.Remove:
                {
                    if (e.OldItems?[0] is PackageContainer project)
                        UnRegisterProject(project);
                }
                break;

            case NotifyCollectionChangedAction.Replace:
                packagesCopy.Clear();

                foreach (var oldProject in e.OldItems?.OfType<PackageContainer>() ?? [])
                {
                    UnRegisterProject(oldProject);
                }

                foreach (var projectToCopy in Projects)
                {
                    RegisterProject(projectToCopy);
                }
                break;
        }
    }

    private void RegisterProject(PackageContainer project)
    {
        if (project.Session is not null)
        {
            throw new InvalidOperationException("Cannot attach a project to more than one session");
        }

        project.SetSessionInternal(this);

        if (project is SolutionProject solutionProject)
        {
            // Note: when loading, package might already be there
            // TODO CSPROJ=XKPKG: skip it in a proper way? (context info)
            if (!VSSolution.Projects.Contains(solutionProject.VSProject))
            {
                // Special case: let's put executable windows project first, so that Visual Studio use them as startup project (first project in .sln)
                var insertPosition = (solutionProject.Type == ProjectType.Executable && solutionProject.Platform == PlatformType.Windows)
                    ? 0
                    : VSSolution.Projects.Count;
                VSSolution.Projects.Insert(insertPosition, solutionProject.VSProject);
            }
        }

        packages.Add(project.Package);
    }

    private void UnRegisterProject(PackageContainer project)
    {
        if (project.Session != this)
        {
            throw new InvalidOperationException("Cannot detach a project that was not attached to this session");
        }

        if (project.Package is not null)
            packages.Remove(project.Package);
        if (project is SolutionProject solutionProject)
        {
            VSSolution.Projects.Remove(solutionProject.VSProject);
        }

        project.SetSessionInternal(null);
    }

    private void PackagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                {
                    if (e.NewItems?[0] is Package package)
                        RegisterPackage(package);
                }
                break;
            case NotifyCollectionChangedAction.Remove:
                {
                    if (e.OldItems?[0] is Package package)
                        UnRegisterPackage(package);
                }
                break;

            case NotifyCollectionChangedAction.Replace:
                packagesCopy.Clear();

                foreach (var oldPackage in e.OldItems?.OfType<Package>() ?? [])
                {
                    UnRegisterPackage(oldPackage);
                }

                foreach (var packageToCopy in Packages)
                {
                    RegisterPackage(packageToCopy);
                }
                break;
        }
    }

    private void RegisterPackage(Package package)
    {
        if (package.IsReadOnly)
            return;
        package.AssetDirtyChanged += OnAssetDirtyChanged;

        // If the package doesn't have any temporary assets, we can freeze it
        if (package.TemporaryAssets.Count == 0)
        {
            FreezePackage(package);
        }

        IsDirty = true;
    }

    /// <summary>
    /// Freeze a package once it is loaded with all its assets
    /// </summary>
    /// <param name="package">The package to freeze.</param>
    private void FreezePackage(Package package)
    {
        if (package.IsReadOnly)
            return;

        // Freeze only when assets are loaded
        if (package.State < PackageState.AssetsReady)
            return;

        // Make sure it's not already been loaded by a previous Save()
        if (!packagesCopy.ContainsKey(package))
            packagesCopy.Add(package, package.Clone());
    }

    private void UnRegisterPackage(Package package)
    {
        if (package.IsReadOnly)
            return;
        package.AssetDirtyChanged -= OnAssetDirtyChanged;

        packagesCopy.Remove(package);

        pendingPackageUpgradesPerPackage.Remove(package);
        packageUpgradeAnswers.Remove(package);

        IsDirty = true;
    }

    private void OnAssetDirtyChanged(AssetItem asset, bool oldValue, bool newValue)
    {
        AssetDirtyChanged?.Invoke(asset, oldValue, newValue);
    }

    private Package? PreLoadPackage(ILogger log, string filePath, PackageLoadParameters loadParameters)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(loadParameters);

        try
        {
            // Load the package without loading any assets
            var package = Package.LoadRaw(log, filePath);

            // Convert UPath to absolute (Package only)
            // Removed for now because it is called again in PackageSession.LoadAssembliesAndAssets (and running it twice result in dirty package)
            // If we remove it from here (and call it only in the other method), templates are not loaded (Because they are loaded via the package store that do not use PreLoadPackage)
            //if (loadParameters.ConvertUPathToAbsolute)
            //{
            //    var analysis = new PackageAnalysis(package, new PackageAnalysisParameters()
            //    {
            //        ConvertUPathTo = UPathType.Absolute,
            //        SetDirtyFlagOnAssetWhenFixingAbsoluteUFile = true,
            //        IsProcessingUPaths = true,
            //    });
            //    analysis.Run(log);
            //}
            // If the package doesn't have a meta name, fix it here (This is supposed to be done in the above disabled analysis - but we still need to do it!)
            if (string.IsNullOrWhiteSpace(package.Meta.Name) && package.FullPath is not null)
            {
                package.Meta.Name = package.FullPath.GetFileNameWithoutExtension();
                package.IsDirty = true;
            }

            // Package has been loaded, register it in constraints so that we force each subsequent loads to use this one (or fails if version doesn't match)
            if (package.Meta.Version is not null)
            {
                constraintProvider.AddConstraint(package.Meta.Name, new PackageVersionRange(package.Meta.Version));
            }

            return package;
        }
        catch (Exception ex)
        {
            log.Error($"Error while pre-loading package [{filePath}]", ex);
        }

        return null;
    }

    /// <summary>
    /// The packages with the ones they depend on first (the session's order otherwise): an assembly's initializer
    /// binds to its dependencies, and those must be the copies their own packages load, not the ones found next to it.
    /// </summary>
    public static List<Package> OrderDependenciesFirst(IReadOnlyList<Package> packages)
    {
        var byName = new Dictionary<string, List<Package>>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            if (!byName.TryGetValue(package.Meta.Name, out var sameName))
                byName.Add(package.Meta.Name, sameName = []);
            sameName.Add(package);
        }

        var ordered = new List<Package>(packages.Count);
        var visited = new HashSet<Package>();
        foreach (var package in packages)
            Visit(package);
        return ordered;

        void Visit(Package package)
        {
            if (!visited.Add(package))
                return;
            foreach (var name in package.LoadDependencyNames)
            {
                if (byName.TryGetValue(name, out var dependencies))
                {
                    foreach (var dependency in dependencies)
                        Visit(dependency);
                }
            }
            ordered.Add(package);
        }
    }

    private bool TryLoadAssemblies(PackageSession session, ILogger log, Package package, PackageLoadParameters loadParameters, Dictionary<string, Package.ProjectFiles> projectFilesCache, [MaybeNullWhen(false)] out AssetLoadingInfo info)
    {
        info = null;
        // Already loaded
        if (package.State >= PackageState.AssetsReady)
            return false;

        // Dependencies could not properly be loaded
        if (package.State < PackageState.DependenciesReady)
            return false;

        // A package upgrade has previously been tried and denied, so let's keep the package in this state
        if (package.State == PackageState.UpgradeFailed)
            return false;

        // Get pending package upgrades
        if (!pendingPackageUpgradesPerPackage.Remove(package, out var pendingPackageUpgrades))
            pendingPackageUpgrades = [];
        try
        {
            // Note: Default state is upgrade failed (for early exit on error/exceptions)
            // We will update to success as soon as loading is finished.
            package.State = PackageState.UpgradeFailed;

            // Prepare asset loading
            var newLoadParameters = loadParameters.Clone();
            newLoadParameters.AssemblyContainer = session.AssemblyContainer;

            // Default package version override
            newLoadParameters.ExtraCompileProperties = [];
            if (loadParameters.ExtraCompileProperties is not null)
            {
                foreach (var property in loadParameters.ExtraCompileProperties)
                {
                    newLoadParameters.ExtraCompileProperties[property.Key] = property.Value;
                }
            }

            if (pendingPackageUpgrades.Count > 0)
            {
                // Need upgrades, let's ask user confirmation
                if (package.Container is SolutionProject project && IsUpgradeStopped(project, pendingPackageUpgrades, log))
                    return false;

                var upgradeAllowed = RequestPackageUpgrade(package, pendingPackageUpgrades, loadParameters, log);

                if (!PackageLoadParameters.ShouldUpgrade(upgradeAllowed))
                {
                    log.Error($"Necessary package migration for [{package.Meta.Name}] has not been allowed");
                    refusedUpgrades.Add(package);
                    return false;
                }

                // UpgradeBeforeAssembliesLoaded already ran, with the dependencies (PreLoadPackageDependencies)
            }

            // Load assemblies. Set the package filename to the path on disk, in case of renaming.
            // TODO: Could referenced projects be associated to other packages than this one?
            newLoadParameters.ExtraCompileProperties.Add("StrideCurrentPackagePath", package.FullPath);
            package.LoadAssemblies(log, newLoadParameters);

            // Load list of assets
            newLoadParameters.AssetFiles = Package.ListAssetFiles(package, true, false, loadParameters.LoadAssetsOfUnknownType, projectFilesCache);
            // Sort them by size (to improve concurrency during load)
            newLoadParameters.AssetFiles.Sort(PackageLoadingAssetFile.FileSizeComparer.Default);

            if (pendingPackageUpgrades.Count > 0)
            {
                // Perform upgrades
                foreach (var pendingPackageUpgrade in pendingPackageUpgrades)
                {
                    var packageUpgrader = pendingPackageUpgrade.PackageUpgrader;
                    var dependencyPackage = pendingPackageUpgrade.DependencyPackage;
                    if (!packageUpgrader.Upgrade(loadParameters, session, log, package, pendingPackageUpgrade.Dependency, dependencyPackage, newLoadParameters.AssetFiles))
                    {
                        ReportOf(session, package, pendingPackageUpgrade)?.AddFailure("Upgrade the package before its assets load");
                        log.Error($"Error while upgrading package [{package.Meta.Name}] for [{pendingPackageUpgrade.Dependency.Name}] from version [{pendingPackageUpgrade.Dependency.Version}] to [{packageUpgrader.Attribute.UpdatedVersionRange}].");
                        failedUpgrades.Add(package);
                        return false;
                    }

                    // Update dependency to reflect new requirement
                    pendingPackageUpgrade.Dependency.Version = pendingPackageUpgrade.PackageUpgrader.Attribute.UpdatedVersionRange;
                }

                // Mark package as dirty
                package.IsDirty = true;
            }
            info = new AssetLoadingInfo(session, log, package, loadParameters, pendingPackageUpgrades, newLoadParameters);
            return true;
        }
        catch (Exception ex)
        {
            log.Error($"Error while pre-loading package [{package.Meta.Name}]", ex);
            if (pendingPackageUpgrades.Count > 0)
            {
                foreach (var pendingPackageUpgrade in pendingPackageUpgrades)
                    ReportOf(session, package, pendingPackageUpgrade)?.AddFailure("Upgrade the package before its assets load", exception: ex);
                failedUpgrades.Add(package);
            }
            return false;
        }
    }

    private static void LoadAssets(PackageSession session, ILogger log, Package package, PackageLoadParameters loadParameters, List<PendingPackageUpgrade> pendingPackageUpgrades, PackageLoadParameters newLoadParameters)
    {
        // Load assets
        package.LoadAssets(log, newLoadParameters);

        // Validate assets from package
        package.ValidateAssets(newLoadParameters.GenerateNewAssetIds, newLoadParameters.RemoveUnloadableObjects, log);

        if (pendingPackageUpgrades.Count > 0)
        {
            // A project it references may have failed its last upgrade step: this one is already changed
            var project = package.Container as SolutionProject;
            if (project is not null && session.IsUpgradeStopped(project, pendingPackageUpgrades, log))
                return;

            // Perform post asset load upgrade
            foreach (var pendingPackageUpgrade in pendingPackageUpgrades)
            {
                var packageUpgrader = pendingPackageUpgrade.PackageUpgrader;
                var dependencyPackage = pendingPackageUpgrade.DependencyPackage;
                if (!packageUpgrader.UpgradeAfterAssetsLoaded(loadParameters, session, log, package, pendingPackageUpgrade.Dependency, dependencyPackage, pendingPackageUpgrade.DependencyVersionBeforeUpgrade))
                {
                    if (project is not null)
                        session.UpgradeReport.Find(project.FullPath, packageUpgrader.Attribute.Name)?.AddFailure("Upgrade the package after its assets loaded");
                    log.Error($"Error while upgrading package [{package.Meta.Name}] for [{pendingPackageUpgrade.Dependency.Name}] from version [{pendingPackageUpgrade.DependencyVersionBeforeUpgrade}] to [{packageUpgrader.Attribute.UpdatedVersionRange}].");
                    session.failedUpgrades.Add(package);
                    return;
                }
            }

            if (project is not null && loadParameters.RecordUpgradedVersions)
            {
                foreach (var pendingPackageUpgrade in pendingPackageUpgrades)
                {
                    var upgrader = pendingPackageUpgrade.PackageUpgrader;
                    if (upgrader.Attribute.UpdatedVersionRange?.MinVersion is { } version)
                        project.UpgradedVersions[upgrader.Attribute.Name] = version.ToString();
                }
            }

            // Mark package as dirty
            package.IsDirty = true;
        }

        // Mark package as ready
        package.State = PackageState.AssetsReady;

        // Freeze the package after loading the assets
        session.FreezePackage(package);
    }

    private static PackageUpgrader? CheckPackageUpgrade(ILogger log, Package dependentPackage, PackageDependency dependency, Package dependencyPackage)
    {
        // Don't do anything if source is a system (read-only) package for now
        // We only want to process local packages
        if (dependentPackage.IsReadOnly)
            return null;

        // Check if package might need upgrading
        var dependentPackagePreviousMinimumVersion = dependency.Version.MinVersion;
        if (dependencyPackage.Meta.Version > dependentPackagePreviousMinimumVersion)
        {
            // Find upgrader for given package
            // Note: If no upgrader is found, we assume it is still compatible with previous versions, so do nothing
            var packageUpgrader = AssetRegistry.GetPackageUpgrader(dependencyPackage.Meta.Name);
            if (packageUpgrader is not null)
            {
                // Check if upgrade is necessary
                if (dependency.Version.MinVersion >= packageUpgrader.Attribute.UpdatedVersionRange.MinVersion)
                {
                    return null;
                }

                // Check if upgrade is allowed
                if (dependency.Version.MinVersion < packageUpgrader.Attribute.PackageMinimumVersion)
                {
                    // Throw an exception, because the package update is not allowed and can't be done
                    throw new InvalidOperationException($"Upgrading package [{dependentPackage.Meta.Name}] to use [{dependencyPackage.Meta.Name}] from version [{dependentPackagePreviousMinimumVersion}] to [{dependencyPackage.Meta.Version}] is not supported");
                }

                log.Info($"Upgrading package [{dependentPackage.Meta.Name}] to use [{dependencyPackage.Meta.Name}] from version [{dependentPackagePreviousMinimumVersion}] to [{dependencyPackage.Meta.Version}] will be required");
                return packageUpgrader;
            }
        }

        return null;
    }

    public class PendingPackageUpgrade : IEquatable<PendingPackageUpgrade>
    {
        public readonly PackageUpgrader PackageUpgrader;
        public readonly PackageDependency Dependency;
        public readonly Package DependencyPackage;
        public readonly PackageVersionRange DependencyVersionBeforeUpgrade;

        public PendingPackageUpgrade(PackageUpgrader packageUpgrader, PackageDependency dependency, Package dependencyPackage)
        {
            PackageUpgrader = packageUpgrader;
            Dependency = dependency;
            DependencyPackage = dependencyPackage;
            DependencyVersionBeforeUpgrade = Dependency.Version;
        }

        /// <summary>
        /// The version the project references, when it was raised by hand above the version its last upgrade recorded, from which
        /// this upgrade starts (see <see cref="PackageUpgrader.UpgradeRecordItem"/>); <c>null</c> otherwise.
        /// </summary>
        public PackageVersion? RaisedByHandTo { get; init; }

        public bool Equals(PendingPackageUpgrade? other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Equals(PackageUpgrader, other.PackageUpgrader)
                && Equals(Dependency, other.Dependency)
                && Equals(DependencyPackage, other.DependencyPackage)
                && Equals(DependencyVersionBeforeUpgrade, other.DependencyVersionBeforeUpgrade);
        }

        public override bool Equals(object? obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            return Equals(obj as PendingPackageUpgrade);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(PackageUpgrader, Dependency, DependencyPackage, DependencyVersionBeforeUpgrade);
        }

        public PendingPackageUpgrade Clone()
        {
            return new PendingPackageUpgrade(PackageUpgrader, Dependency.Clone(), DependencyPackage) { RaisedByHandTo = RaisedByHandTo };
        }
    }

    private static PackageAnalysisParameters GetPackageAnalysisParametersForLoad()
    {
        return new PackageAnalysisParameters()
        {
            IsPackageCheckDependencies = true,
            IsProcessingAssetReferences = true,
            IsLoggingAssetNotFoundAsError = true,
        };
    }
}
