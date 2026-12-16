// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using NuGet.Common;
using Stride.Assets.Presentation.AssetEditors.ScriptEditor;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Components.Build;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Collections;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Assets.Presentation.ViewModels;
using Project = Microsoft.CodeAnalysis.Project;

namespace Stride.Assets.Presentation.AssetEditors
{
    public enum AssemblyChangeType
    {
        /// <summary>The compiled assembly binary changed.</summary>
        Binary,
        /// <summary>The .csproj changed: reload the MSBuild project and Roslyn workspace.</summary>
        Project,
        /// <summary>A .cs file was added/removed/renamed: reconcile the asset tree, no MSBuild/workspace reload.</summary>
        ProjectAssets,
        /// <summary>A .cs file's content changed: reload its document text only.</summary>
        Source,
        /// <summary>The project's editor loadability (StrideContainsAssetTypes) flipped: load or unload its assembly.</summary>
        Loadability,
        /// <summary>An assembly this one depends on is being reloaded: rebuild and reload it too.</summary>
        Dependency,
        /// <summary>A shader file or a folder under a project changed. It only goes through <see cref="ProjectWatcher.ShaderChange"/>.</summary>
        ShaderFile,
    }

    public class AssemblyChangedEvent
    {
        public AssemblyChangedEvent(PackageLoadedAssembly assembly, AssemblyChangeType changeType, string changedFile, Project project)
        {
            Assembly = assembly;
            ChangeType = changeType;
            ChangedFile = changedFile;
            Project = project;
        }

        /// <summary>The kind of change that occurred.</summary>
        public AssemblyChangeType ChangeType { get; set; }

        /// <summary>The tracked assembly the change applies to.</summary>
        public PackageLoadedAssembly Assembly { get; set; }

        /// <summary>The full path of the file that changed.</summary>
        public string ChangedFile { get; set; }

        /// <summary>The Roslyn project the change applies to.</summary>
        public Project Project { get; set; }

        /// <summary>For a .cs change, the underlying file change type.</summary>
        public FileEventChangeType SourceChangeType { get; set; }

        /// <summary>For a renamed .cs file, the previous full path.</summary>
        public string OldChangedFile { get; set; }

        /// <summary>For a <see cref="AssemblyChangeType.Loadability"/> change, the package to load/unload.</summary>
        public PackageViewModel Package { get; set; }
    }

    public class ProjectWatcher : IDisposable
    {
        private readonly LoggerResult logger;
        private readonly TrackingCollection<TrackedAssembly> trackedAssemblies;
        // Assemblies of dependency packages built locally (a dev-redirect's source tree), whose binary can change
        private readonly List<PackageLoadedAssembly> devBuildAssemblies = new List<PackageLoadedAssembly>();
        // Guards trackedAssemblies and devBuildAssemblies mutations/enumerations: mutated from package changes, enumerated on the dataflow thread.
        private readonly object trackedAssembliesLock = new object();
        private readonly BufferBlock<FileEvent> fileChanged = new BufferBlock<FileEvent>();
        private readonly IDisposable fileChangedLink1;
        private readonly IDisposable fileChangedLink2;
        private IDisposable assemblyChangedLink;
        private readonly DirectoryWatcher directoryWatcher;
        // The watched files, to find the changes the watcher missed
        private readonly FileWriteTimes fileTimes = new FileWriteTimes();
        private readonly SessionViewModel session;
        private readonly bool trackBinaries;
        private readonly Lazy<string[]> packageFolders;
        private TaskCompletionSource<bool> initializedTaskSource;
        private Project gameExecutable;

        private CancellationTokenSource batchChangesCancellationTokenSource = new CancellationTokenSource();
        // Source/project changes for ALL tracked projects (feeds the Roslyn workspace via CodeViewModel).
        public IAsyncEnumerable<List<AssemblyChangedEvent>> SourceChange;
        // Changes for editor-loaded projects only (non-null Assembly); feeds the assembly-reload path.
        public IAsyncEnumerable<List<AssemblyChangedEvent>> AssemblyChange;
        // Shader file changes, kept apart so that they start no assembly recompile or reload.
        public IAsyncEnumerable<List<AssemblyChangedEvent>> ShaderChange;

        private MSBuildWorkspace msbuildWorkspace;
        private bool solutionOpened;
        private readonly SemaphoreSlim solutionLock = new SemaphoreSlim(1, 1);

        private Lazy<Task<RoslynHost>> roslynHost;

        private RoslynHost CreateRoslynHost()
        {
            try
            {
                return new RoslynHost();
            }
            catch (Exception e)
            {
                logger.Error($"Could not create {nameof(RoslynHost)}", e);
                throw;
            }
        }

        public ProjectWatcher(SessionViewModel session, LoggerResult logger, bool trackBinaries = true)
        {
            trackedAssemblies = new TrackingCollection<TrackedAssembly>();

            this.trackBinaries = trackBinaries;
            this.session = session;
            this.logger = logger;
            packageFolders = new Lazy<string[]>(() => GetPackageFolders(session.RootDirectory));

            roslynHost = AsyncLazy.New(CreateRoslynHost);

            session.LocalPackages.CollectionChanged += LocalPackagesChanged;
            session.StorePackages.CollectionChanged += StorePackagesChanged;

            directoryWatcher = new DirectoryWatcher();
            directoryWatcher.Modified += directoryWatcher_Modified;
            directoryWatcher.ChangesMissed += directoryWatcher_ChangesMissed;

            var fileChangedTransform = new TransformBlock<FileEvent, AssemblyChangedEvent>(x => FileChangeTransformation(x));
            fileChangedLink1 = fileChanged.LinkTo(fileChangedTransform);
            fileChangedLink2 = fileChangedTransform.LinkTo(SourceChangedBroadcast);
            // Editor-loaded projects only reach the assembly-reload path; unloaded heads never do,
            // except for loadability flips, which are exactly the "should now (un)load" signal.
            assemblyChangedLink = SourceChangedBroadcast.LinkTo(AssemblyChangedBroadcast, e => e != null && (e.Assembly != null || e.ChangeType == AssemblyChangeType.Loadability));

            SourceChange = BatchChanges(SourceChangedBroadcast, loadedOnly: false);
            AssemblyChange = BatchChanges(AssemblyChangedBroadcast, loadedOnly: true);
            ShaderChange = BatchChanges(ShaderChangedBroadcast, loadedOnly: false);
        }

        private async IAsyncEnumerable<List<AssemblyChangedEvent>> BatchChanges(ISourceBlock<AssemblyChangedEvent> source, bool loadedOnly)
        {
            var buffer = new BufferBlock<AssemblyChangedEvent>();
            using (source.LinkTo(buffer))
            {
                while (!batchChangesCancellationTokenSource.IsCancellationRequested)
                {
                    var hasChanged = false;
                    var assemblyChanges = new List<AssemblyChangedEvent>();
                    do
                    {
                        var assemblyChange = await buffer.ReceiveAsync(batchChangesCancellationTokenSource.Token);

                        if (assemblyChange == null)
                            continue;

                        assemblyChanges.Add(assemblyChange);
                        var project = assemblyChange.Project;
                        // Only binary/project structural changes fan out to dependent assemblies;
                        // source-content and asset-membership changes are local to their own project.
                        // A dev build has no project here: its dependents are found when reloading.
                        var referencedProjects = project != null && assemblyChange.ChangeType is AssemblyChangeType.Binary or AssemblyChangeType.Project
                            ? msbuildWorkspace.CurrentSolution.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(project.Id)
                            : Enumerable.Empty<ProjectId>();
                        var trackedSnapshot = SnapshotTrackedAssemblies();
                        foreach (var referenceProject in referencedProjects)
                        {
                            var foundProject = msbuildWorkspace.CurrentSolution.GetProject(referenceProject);
                            if (foundProject is null)
                                continue;
                            var assemblyName = foundProject.AssemblyName;
                            var target = trackedSnapshot.FirstOrDefault(x => x.Project.AssemblyName == assemblyName);
                            if (target != null)
                            {
                                // On the assembly-reload path, skip dependents the editor doesn't load (no assembly to reload).
                                if (loadedOnly && target.LoadedAssembly == null)
                                    continue;
                                string file = assemblyChange.ChangedFile;
                                if (assemblyChange.ChangeType == AssemblyChangeType.Binary)
                                {
                                    // The executable is tracked without a LoadedAssembly; it has no binary path to report.
                                    if (target.LoadedAssembly == null)
                                        continue;
                                    file = target.LoadedAssembly.Path;
                                }
                                else if (assemblyChange.ChangeType == AssemblyChangeType.Project)
                                {
                                    file = target.Project.FilePath;
                                }
                                assemblyChanges.Add(new AssemblyChangedEvent(target.LoadedAssembly, assemblyChange.ChangeType, file, target.Project));
                            }
                        }

                        if (!hasChanged)
                        {
                            // After the first change, wait for more changes
                            await Task.Delay(TimeSpan.FromMilliseconds(500), batchChangesCancellationTokenSource.Token);
                            hasChanged = true;
                        }

                    } while (!hasChanged || buffer.Count > 0);

                    // Merge files that were modified multiple time (a csproj change can carry both a
                    // Project and a Loadability event, so the change type is part of the key)
                    assemblyChanges = assemblyChanges.GroupBy(x => (x.ChangedFile, x.ChangeType)).Select(x => x.Last()).ToList();

                    yield return assemblyChanges;
                }
            }
        }
        // All tracked-project changes (fed by the file-change transform).
        public BroadcastBlock<AssemblyChangedEvent> SourceChangedBroadcast { get; } = new BroadcastBlock<AssemblyChangedEvent>(null);

        // Editor-loaded projects only (non-null Assembly); a filtered view of SourceChangedBroadcast.
        public BroadcastBlock<AssemblyChangedEvent> AssemblyChangedBroadcast { get; } = new BroadcastBlock<AssemblyChangedEvent>(null);

        // Shader files and folders under a tracked project.
        public BroadcastBlock<AssemblyChangedEvent> ShaderChangedBroadcast { get; } = new BroadcastBlock<AssemblyChangedEvent>(null);

        public Project CurrentGameLibrary
        {
            get
            {
                // The game code is a project whose assembly the editor loads: a library, or an executable that sets StrideContainsAssetTypes
                var project = session.CurrentProject as ProjectViewModel;
                if (project?.Package.Container is not SolutionProject { ShouldLoadAssemblyInEditor: true })
                    return null;

                return SnapshotTrackedAssemblies().FirstOrDefault(x => new UFile(x.Project.FilePath) == project.ProjectPath)?.Project;
            }
        }

        public Task<RoslynHost> RoslynHost => roslynHost.Value;

        public Project CurrentGameExecutable => gameExecutable;

        /// <summary>All projects currently loaded in the shared MSBuild solution (any csproj, not just tracked libraries).</summary>
        public IEnumerable<Project> GetLoadedProjects() => msbuildWorkspace?.CurrentSolution.Projects ?? Enumerable.Empty<Project>();

        public TrackingCollection<TrackedAssembly> TrackedAssemblies => trackedAssemblies;

        /// <summary>
        /// The changed assemblies plus the loaded assemblies whose package depends on them, dependencies first.
        /// </summary>
        public List<TrackedAssembly> GetAssembliesToReload(IEnumerable<PackageLoadedAssembly> changedAssemblies)
        {
            var changed = new HashSet<PackageLoadedAssembly>(changedAssemblies);
            var tracked = SnapshotTrackedAssemblies().Where(x => x.LoadedAssembly != null && x.Package?.Package.Meta.Name != null).ToList();
            var changedNames = new HashSet<string>(tracked.Where(x => changed.Contains(x.LoadedAssembly)).Select(x => x.Package.Package.Meta.Name), StringComparer.OrdinalIgnoreCase);
            if (changedNames.Count == 0)
                return new List<TrackedAssembly>();

            var toReload = tracked.Where(x => changedNames.Contains(x.Package.Package.Meta.Name)
                                              || x.Package.Package.LoadDependencyNames.Any(changedNames.Contains)).ToList();

            var order = PackageSession.OrderDependenciesFirst(toReload.Select(x => x.Package.Package).Distinct().ToList());
            return toReload.OrderBy(x => order.IndexOf(x.Package.Package)).ToList();
        }

        /// <summary>Thread-safe snapshot of the tracked assemblies for enumeration off the mutating thread.</summary>
        public List<TrackedAssembly> SnapshotTrackedAssemblies()
        {
            lock (trackedAssembliesLock)
                return trackedAssemblies.ToList();
        }

        public void Dispose()
        {
            batchChangesCancellationTokenSource.Cancel();

            session.LocalPackages.CollectionChanged -= LocalPackagesChanged;
            session.StorePackages.CollectionChanged -= StorePackagesChanged;
            directoryWatcher.Dispose();
            fileChangedLink1.Dispose();
            fileChangedLink2.Dispose();
            assemblyChangedLink?.Dispose();
        }

        public async Task Initialize()
        {
            if (initializedTaskSource == null)
            {
                initializedTaskSource = new TaskCompletionSource<bool>();

                // Snapshot: TrackPackage awaits, and concurrent additions invalidate the enumerator.
                foreach (var package in session.LocalPackages.ToList())
                    await TrackPackage(package);
                foreach (var package in session.StorePackages.ToList())
                    TrackDevBuild(package);

                // Locate the current package's game executable and track it, so external changes to its
                // scripts sync too (the executable isn't tracked as a library assembly).
                // TODO: Handle current package changes. Detect this as part of the package solution.
                var gameExecutableViewModel = session.CurrentProject as ProjectViewModel;
                if (gameExecutableViewModel?.Type == ProjectType.Executable && gameExecutableViewModel.IsLoaded)
                {
                    gameExecutable = await OpenProject(gameExecutableViewModel.ProjectPath);
                    if (gameExecutable != null)
                    {
                        directoryWatcher.Track(gameExecutableViewModel.ProjectPath);
                        TrackProjectDocuments(gameExecutable, gameExecutableViewModel.PackagePath.GetFullDirectory());
                        lock (trackedAssembliesLock)
                        {
                            if (!trackedAssemblies.Any(x => string.Equals(x.Project?.FilePath, gameExecutable.FilePath, StringComparison.OrdinalIgnoreCase)))
                                trackedAssemblies.Add(new TrackedAssembly { Package = gameExecutableViewModel, Project = gameExecutable });
                        }
                    }
                }

                initializedTaskSource.SetResult(true);
            }
            else
            {
                await initializedTaskSource.Task;
            }
        }

        public async Task ReceiveAndDiscardChanges(TimeSpan batchInterval, CancellationToken cancellationToken)
        {
            var hasChanged = false;
            var buffer = new BufferBlock<AssemblyChangedEvent>();
            using (SourceChangedBroadcast.LinkTo(buffer))
            {
                do
                {
                    var assemblyChange = await buffer.ReceiveAsync(cancellationToken);

                    if (assemblyChange != null && !hasChanged)
                    {
                        // After the first change, wait for more changes
                        await Task.Delay(batchInterval, cancellationToken);
                        hasChanged = true;
                    }

                } while (!hasChanged || fileChanged.Count > 0);
            }
        }

        private async Task<AssemblyChangedEvent> FileChangeTransformation(FileEvent e)
        {
            var renameEvent = e as FileRenameEvent;
            // For a rename, the old path is what identifies the existing document/tracked assembly,
            // and the new path has the content (a tool that saves through a temporary file renames it to the real name).
            var changedFile = renameEvent?.OldFullPath ?? e.FullPath;

            PostShaderFileChanges(e, renameEvent);

            // A dev build of a dependency package was rebuilt: no project here, its binary is the change
            List<PackageLoadedAssembly> devBuildSnapshot;
            lock (trackedAssembliesLock)
                devBuildSnapshot = devBuildAssemblies.ToList();
            foreach (var devBuildAssembly in devBuildSnapshot)
            {
                if (string.Equals(devBuildAssembly.Path, changedFile, StringComparison.OrdinalIgnoreCase))
                    return new AssemblyChangedEvent(devBuildAssembly, AssemblyChangeType.Binary, changedFile, null);
            }

            foreach (var trackedAssembly in SnapshotTrackedAssemblies())
            {
                // Report change of the assembly binary (the executable is tracked without a LoadedAssembly).
                if (trackedAssembly.LoadedAssembly != null && string.Equals(trackedAssembly.LoadedAssembly.Path, changedFile, StringComparison.OrdinalIgnoreCase))
                    return new AssemblyChangedEvent(trackedAssembly.LoadedAssembly, AssemblyChangeType.Binary, changedFile, trackedAssembly.Project);

                // The .csproj itself changed: reload the MSBuild project and Roslyn workspace.
                var projectFile = trackedAssembly.Project.FilePath;
                if (string.Equals(projectFile, changedFile, StringComparison.OrdinalIgnoreCase) || string.Equals(projectFile, e.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    // One save raises several events, handled one after the other (each waits for the reload below).
                    // An empty file is a save in progress: a later event brings its content. The same content as
                    // the last load, once what no build reads is left out (VSProjectHelper.WithoutBuildNeutralItems), has nothing new.
                    var projectFileContent = TryReadProjectFile(projectFile);
                    if (projectFileContent == string.Empty || (projectFileContent != null && projectFileContent == trackedAssembly.ProjectFileContent))
                        return null;

                    await UpdateProject(trackedAssembly, forceReload: true);
                    CheckLoadabilityChanged(trackedAssembly);
                    return new AssemblyChangedEvent(trackedAssembly.LoadedAssembly, AssemblyChangeType.Project, trackedAssembly.Project.FilePath, trackedAssembly.Project);
                }

                // Only handle .cs files under this project's directory (DefaultItems auto import *.cs), at either path of a rename.
                // TODO: Check actual unevaluated .csproj to get the auto includes/excludes?
                var directoryName = Path.GetDirectoryName(projectFile) + Path.DirectorySeparatorChar;
                if (!IsProjectScript(changedFile, directoryName) && !IsProjectScript(e.FullPath, directoryName))
                    continue;

                switch (e.ChangeType)
                {
                    // File membership changed: reconcile the asset tree (no MSBuild/workspace reload).
                    case FileEventChangeType.Created:
                    case FileEventChangeType.Deleted:
                    case FileEventChangeType.Renamed:
                        return new AssemblyChangedEvent(trackedAssembly.LoadedAssembly, AssemblyChangeType.ProjectAssets, e.FullPath, trackedAssembly.Project)
                        {
                            SourceChangeType = e.ChangeType,
                            OldChangedFile = renameEvent?.OldFullPath,
                        };

                    // Content changed: reload just this document's text.
                    case FileEventChangeType.Changed:
                        return new AssemblyChangedEvent(trackedAssembly.LoadedAssembly, AssemblyChangeType.Source, changedFile, trackedAssembly.Project)
                        {
                            SourceChangeType = FileEventChangeType.Changed,
                        };
                }
            }

            return null;
        }

        private static bool IsProjectScript(string path, string projectDirectory)
        {
            return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                && (Path.GetDirectoryName(path) + Path.DirectorySeparatorChar).StartsWith(projectDirectory, StringComparison.OrdinalIgnoreCase);
        }

        private void PostShaderFileChanges(FileEvent e, FileRenameEvent renameEvent)
        {
            // A fault here would end the transform block, and with it all file tracking.
            try
            {
                var isDirectory = e.ChangeType is FileEventChangeType.Created or FileEventChangeType.Renamed && Directory.Exists(e.FullPath);
                var projectDirectories = SnapshotTrackedAssemblies().Select(x => Path.GetDirectoryName(x.Project.FilePath)).ToList();
                foreach (var path in renameEvent != null ? new[] { renameEvent.OldFullPath, e.FullPath } : new[] { e.FullPath })
                {
                    if (projectDirectories.Any(x => ProjectShaderChanges.IsTouched(path, x, e.ChangeType, isDirectory)))
                        ShaderChangedBroadcast.Post(new AssemblyChangedEvent(null, AssemblyChangeType.ShaderFile, path, null));
                }
            }
            catch (Exception ex)
            {
                logger.Error($"Failed to process the change of '{e.FullPath}'", ex);
            }
        }

        // Re-reads StrideContainsAssetTypes from the csproj and, if editor loadability flipped compared to
        // the currently loaded state, emits a Loadability event so the reload path can load/unload it.
        private void CheckLoadabilityChanged(TrackedAssembly trackedAssembly)
        {
            if (trackedAssembly.Package?.Package.Container is not SolutionProject solutionProject || solutionProject.FullPath == null)
                return;

            var rawValue = VSProjectHelper.GetProjectPropertyValue(solutionProject.FullPath.ToOSPath(), SolutionProject.ContainsAssetTypesProperty);
            solutionProject.ContainsAssetTypes = bool.TryParse(rawValue, out var parsed) ? parsed : null;

            var isLoaded = trackedAssembly.LoadedAssembly != null;
            if (solutionProject.ShouldLoadAssemblyInEditor == isLoaded)
                return;

            SourceChangedBroadcast.Post(new AssemblyChangedEvent(trackedAssembly.LoadedAssembly, AssemblyChangeType.Loadability, trackedAssembly.Project.FilePath, trackedAssembly.Project)
            {
                Package = trackedAssembly.Package,
            });
        }

        /// <summary>
        /// Re-syncs the tracked LoadedAssembly after a loadability flip. The tracked set itself doesn't
        /// change: projects stay tracked (and in the Roslyn workspace) whether loaded or not.
        /// </summary>
        public void RefreshLoadedAssembly(PackageViewModel package)
        {
            lock (trackedAssembliesLock)
            {
                foreach (var trackedAssembly in trackedAssemblies)
                {
                    if (trackedAssembly.Package != package)
                        continue;
                    trackedAssembly.LoadedAssembly = package.LoadedAssemblies.FirstOrDefault();
                    if (trackBinaries && trackedAssembly.LoadedAssembly != null)
                        TrackFile(trackedAssembly.LoadedAssembly.Path);
                }
            }
        }

        private async void LocalPackagesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            // async void event handler: an unhandled throw would crash the process, so guard the body.
            try
            {
                if (e.OldItems != null)
                {
                    foreach (PackageViewModel oldItem in e.OldItems)
                        UntrackPackage(oldItem);
                }

                if (e.NewItems != null)
                {
                    foreach (PackageViewModel newItem in e.NewItems)
                        await TrackPackage(newItem);
                }
            }
            catch (Exception ex)
            {
                logger.Error("Failed to track local package changes", ex);
            }
        }

        private void StorePackagesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            try
            {
                if (e.OldItems != null)
                {
                    lock (trackedAssembliesLock)
                    {
                        foreach (PackageViewModel oldItem in e.OldItems)
                            devBuildAssemblies.RemoveAll(oldItem.LoadedAssemblies.Contains);
                    }
                }

                if (e.NewItems != null)
                {
                    foreach (PackageViewModel newItem in e.NewItems)
                        TrackDevBuild(newItem);
                }
            }
            catch (Exception ex)
            {
                logger.Error("Failed to track dependency package changes", ex);
            }
        }

        /// <summary>
        /// Tracks the assemblies of a dependency package that a local build produces (a dev-redirect points at its source
        /// tree): a rebuild changes them. A package from the NuGet cache never changes for its version.
        /// </summary>
        private void TrackDevBuild(PackageViewModel package)
        {
            if (!package.IsLoaded || !trackBinaries)
                return;

            foreach (var loadedAssembly in package.LoadedAssemblies)
            {
                if (string.IsNullOrEmpty(loadedAssembly.Path) || IsInPackageCache(loadedAssembly.Path))
                    continue;

                TrackFile(loadedAssembly.Path);
                lock (trackedAssembliesLock)
                {
                    if (!devBuildAssemblies.Contains(loadedAssembly))
                        devBuildAssemblies.Add(loadedAssembly);
                }
            }
        }

        private bool IsInPackageCache(string path)
        {
            var fullPath = Path.GetFullPath(path);
            return packageFolders.Value.Any(folder => fullPath.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        }

        // The global packages folder and the fallback folders, from the NuGet settings the session's restore reads
        internal static string[] GetPackageFolders(string settingsRoot)
        {
            var pathContext = NuGet.Configuration.NuGetPathContext.Create(NuGet.Configuration.Settings.LoadDefaultSettings(settingsRoot));
            return pathContext.FallbackPackageFolders.Prepend(pathContext.UserPackageFolder)
                .Select(x => Path.TrimEndingDirectorySeparator(Path.GetFullPath(x)) + Path.DirectorySeparatorChar)
                .ToArray();
        }

        private void UntrackPackage(PackageViewModel package)
        {
            // TODO: Properly untrack all files
            lock (trackedAssembliesLock)
                trackedAssemblies.RemoveWhere(trackedAssembly => trackedAssembly.Package == package);
        }

        private async Task TrackPackage(PackageViewModel package)
        {
            if (!package.IsLoaded)
                return;

            foreach (var loadedAssembly in package.LoadedAssemblies)
            {
                // Track the assembly binary
                if (trackBinaries)
                    TrackFile(loadedAssembly.Path);

                // Track the project file
                if (loadedAssembly.ProjectReference == null)
                    continue;

                directoryWatcher.Track(loadedAssembly.ProjectReference.Location);

                var trackedAssembly = new TrackedAssembly { Package = package, LoadedAssembly = loadedAssembly };

                // Track project source code
                if (await UpdateProject(trackedAssembly))
                {
                    lock (trackedAssembliesLock)
                        trackedAssemblies.Add(trackedAssembly);
                }
            }

            // Track the project of a package whose assembly isn't editor-loaded (exe heads,
            // ContainsAssetTypes=false libraries): csproj/source changes still sync to Roslyn,
            // and a ContainsAssetTypes flip can be detected.
            if (package.LoadedAssemblies.Count == 0 && package is ProjectViewModel projectViewModel)
            {
                var project = await OpenProject(projectViewModel.ProjectPath);
                if (project != null)
                {
                    directoryWatcher.Track(projectViewModel.ProjectPath);
                    TrackProjectDocuments(project, projectViewModel.PackagePath.GetFullDirectory());
                    lock (trackedAssembliesLock)
                    {
                        if (!trackedAssemblies.Any(x => string.Equals(x.Project?.FilePath, project.FilePath, StringComparison.OrdinalIgnoreCase)))
                            trackedAssemblies.Add(new TrackedAssembly { Package = package, Project = project });
                    }
                }
            }

            // TODO: Detect changes to loaded assemblies?
        }

        // TODO: Properly untrack removed documents
        private async Task<bool> UpdateProject(TrackedAssembly trackedAssembly, bool forceReload = false)
        {
            UFile location;
            if (trackedAssembly.Project?.FilePath is { } existingPath)
            {
                // Reload from the known project path (also covers projects without a LoadedAssembly, e.g. the executable).
                location = new UFile(existingPath);
            }
            else
            {
                location = trackedAssembly.LoadedAssembly.ProjectReference.Location;
                if (location.IsRelative)
                {
                    location = UPath.Combine(trackedAssembly.Package.PackagePath.GetFullDirectory(), location);
                }
            }

            var projectFileContent = TryReadProjectFile(location.ToOSPath());
            var project = await OpenProject(location, forceReload);
            if (project == null)
                return false;

            trackedAssembly.Project = project;
            trackedAssembly.ProjectFileContent = projectFileContent;
            TrackProjectDocuments(project, trackedAssembly.Package.PackagePath.GetFullDirectory());
            return true;
        }

        private static string TryReadProjectFile(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return VSProjectHelper.WithoutBuildNeutralItems(reader.ReadToEnd());
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Tracks the source documents of a project (limited to the package/project folders) for change notifications.</summary>
        private void TrackProjectDocuments(Project project, UDirectory packageDirectory)
        {
            var projectDirectory = new UFile(project.FilePath).GetFullDirectory();

            // A new shader file can appear in any folder of the project, not only in one that holds a document
            directoryWatcher.Track(projectDirectory.ToOSPath());

            foreach (var document in project.Documents)
            {
                // Limit ourselves to our package subfolders or project folders
                if (!packageDirectory.Contains(new UFile(document.FilePath))
                    && !projectDirectory.Contains(new UFile(document.FilePath)))
                    continue;

                directoryWatcher.Track(document.FilePath);
            }

            fileTimes.Add(project.FilePath);
            foreach (var file in GameCodeWatcher.EnumerateProjectFiles(projectDirectory.ToOSPath(), IsSourceFile))
                fileTimes.Add(file);
        }

        private void TrackFile(string path)
        {
            // An assembly loaded from memory, or a project that was not built, has no file
            if (string.IsNullOrEmpty(path))
                return;
            directoryWatcher.Track(path);
            fileTimes.Add(path);
        }

        /// <summary>Whether a file of a project is a file whose events the watcher handles: a script or a shader.</summary>
        private static bool IsSourceFile(string path)
        {
            return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || ProjectShaderChanges.IsShaderFile(path);
        }

        private async Task<Project> OpenProject(UFile projectPath, bool forceReload = false)
        {
            var solution = await EnsureSolutionOpened(forceReload);
            var osPath = projectPath.ToOSPath();
            // Path match is case-insensitive; a multi-targeted project yields one entry per TFM (any works here).
            var project = solution.Projects.FirstOrDefault(x => string.Equals(x.FilePath, osPath, StringComparison.OrdinalIgnoreCase))
                ?? await AddProjectToWorkspace(osPath);
            if (project == null)
                logger.Warning($"[ScriptWorkspace] Could not load project '{osPath}' into the script workspace.");
            return project;
        }

        /// <summary>
        /// Adds a project the opened solution does not hold, with the projects it references, and returns it. A
        /// project added to the session after the solution was opened (Add plugin, Add library) is one of those.
        /// </summary>
        private async Task<Project> AddProjectToWorkspace(string osPath)
        {
            // Serialize workspace mutations, as EnsureSolutionOpened does
            await solutionLock.WaitAsync();
            try
            {
                // Another caller may have added it while waiting (a project referenced by one just added)
                var project = msbuildWorkspace.CurrentSolution.Projects.FirstOrDefault(x => string.Equals(x.FilePath, osPath, StringComparison.OrdinalIgnoreCase));
                if (project != null)
                    return project;

                return await msbuildWorkspace.OpenProjectAsync(osPath);
            }
            catch (Exception e)
            {
                logger.Verbose($"[ScriptWorkspace] Could not add project '{osPath}' to the script workspace: {e.Message}");
                return null;
            }
            finally
            {
                solutionLock.Release();
            }
        }

        /// <summary>
        /// Opens the solution into the shared <see cref="msbuildWorkspace"/> once (or reloads it on <paramref name="forceReload"/>).
        /// A session with no solution (opened from a .csproj or a .sdpkg) opens nothing here: <see cref="OpenProject"/>
        /// adds each project, and a reload reopens the projects already in the workspace.
        /// </summary>
        private async Task<Solution> EnsureSolutionOpened(bool forceReload)
        {
            // Serialize workspace init/reopen: concurrent callers (package changes, file changes, init)
            // must not race on the non-thread-safe MSBuildWorkspace.
            await solutionLock.WaitAsync();
            try
            {
                if (msbuildWorkspace == null)
                {
                    var host = await RoslynHost;
                    // The restore's own messages (NuGet audit, ...) are logged by the restore and the game build; replayed by each design-time build they read as workspace failures
                    var properties = ImmutableDictionary<string, string>.Empty.Add("EmitAssetsLogMessages", "false");
                    msbuildWorkspace = MSBuildWorkspace.Create(properties, host.HostServices);
                }

                if (!solutionOpened || forceReload)
                {
                    if (!string.IsNullOrEmpty(session.SolutionPath))
                        await msbuildWorkspace.OpenSolutionAsync(session.SolutionPath.ToOSPath());
                    else if (solutionOpened)
                        await ReopenProjects();
                    solutionOpened = true;

                    // Surface design-time build issues instead of swallowing them (empty-document symptoms).
                    foreach (var diagnostic in msbuildWorkspace.Diagnostics)
                    {
                        if (diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
                            logger.Warning($"[ScriptWorkspace] {diagnostic.Message}");
                        else
                            logger.Verbose($"[ScriptWorkspace] {diagnostic.Message}");
                    }

                    // Reopening mints new project ids, so rebind existing snapshots to the fresh solution.
                    foreach (var tracked in SnapshotTrackedAssemblies())
                    {
                        var refreshed = msbuildWorkspace.CurrentSolution.Projects.FirstOrDefault(x => string.Equals(x.FilePath, tracked.Project?.FilePath, StringComparison.OrdinalIgnoreCase));
                        if (refreshed != null)
                            tracked.Project = refreshed;
                    }
                }

                return msbuildWorkspace.CurrentSolution;
            }
            finally
            {
                solutionLock.Release();
            }
        }

        /// <summary>
        /// Reloads a workspace that has no solution: closes it and opens again the projects it held. The caller holds
        /// <see cref="solutionLock"/>.
        /// </summary>
        private async Task ReopenProjects()
        {
            var projectPaths = msbuildWorkspace.CurrentSolution.Projects.Select(x => x.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            msbuildWorkspace.CloseSolution();
            foreach (var projectPath in projectPaths)
            {
                // Already opened as a reference of a project reopened before it
                if (msbuildWorkspace.CurrentSolution.Projects.Any(x => string.Equals(x.FilePath, projectPath, StringComparison.OrdinalIgnoreCase)))
                    continue;

                try
                {
                    await msbuildWorkspace.OpenProjectAsync(projectPath);
                }
                catch (Exception e)
                {
                    logger.Warning($"[ScriptWorkspace] Could not reload project '{projectPath}': {e.Message}");
                }
            }
        }

        private void directoryWatcher_Modified(object sender, FileEvent e)
        {
            RecordEvent(e.FullPath);
            if (e is FileRenameEvent renameEvent)
                RecordEvent(renameEvent.OldFullPath);
            fileChanged.Post(e);
        }

        private void RecordEvent(string path)
        {
            if (IsSourceFile(path) || fileTimes.Contains(path))
                fileTimes.Update(path);
        }

        private void directoryWatcher_ChangesMissed(object sender, ChangesMissedEventArgs e)
        {
            // The watch of a folder failed (its events overflowed during a build) and started again: the files that changed
            // meanwhile are found from their last write times, and go through the same steps as the events of the watcher
            var currentFiles = new List<string>();
            var projectDirectories = SnapshotTrackedAssemblies()
                .Select(x => x.Project?.FilePath)
                .Where(x => x != null)
                .Select(x => Path.GetDirectoryName(x))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var projectDirectory in projectDirectories)
            {
                if (FileWriteTimes.IsUnder(projectDirectory, e.Directory))
                    currentFiles.AddRange(GameCodeWatcher.EnumerateProjectFiles(projectDirectory, IsSourceFile));
                else if (FileWriteTimes.IsUnder(e.Directory, projectDirectory))
                    currentFiles.AddRange(GameCodeWatcher.EnumerateProjectFiles(e.Directory, IsSourceFile));
            }

            foreach (var change in fileTimes.Reconcile(e.Directory, currentFiles))
                fileChanged.Post(change);
        }

        public class TrackedAssembly
        {
            public PackageViewModel Package { get; set; }

            public PackageLoadedAssembly LoadedAssembly { get; set; }

            public Project Project { get; set; }

            /// <summary>The .csproj text when <see cref="Project"/> was loaded, as <see cref="VSProjectHelper.WithoutBuildNeutralItems"/> returns it, or null if it could not be read.</summary>
            public string ProjectFileContent { get; set; }
        }
    }
}
