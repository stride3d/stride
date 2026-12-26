// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Editor.Internal;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Assets.Yaml;
using Stride.Core.Annotations;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Presentation.Dirtiables;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.Windows;
using Stride.Core.Storage;
using Stride.Core.Translation;

namespace Stride.Core.Assets.Editor.ViewModels
{
    /// <summary>
    /// Watches the asset files of the editable packages of a session, and brings into the session the changes another program makes to them:
    /// a changed asset is reloaded from its file (once its unsaved changes, if any, are confirmed to be discarded), and a new asset file adds its asset.
    /// </summary>
    /// <remarks>
    /// A file whose content is the one the session has last saved for its asset, or would save for it, is not a change.
    /// </remarks>
    internal sealed class ExternalAssetChangeTracker : IDisposable
    {
        // A program writing a file raises several events: the files are processed once they have been quiet for this long
        private const int QuietDelay = 500;

        private static readonly Logger Log = GlobalLogger.GetLogger("ExternalAssetChanges");

        private readonly SessionViewModel session;
        private readonly DirectoryWatcher watcher;
        private readonly HashSet<string> trackedFolders = new(StringComparer.OrdinalIgnoreCase);
        // The asset files of the watched folders, to find the changes the watcher missed
        private readonly FileWriteTimes fileTimes = new();
        private readonly HashSet<string> pendingFiles = new(StringComparer.OrdinalIgnoreCase);
        // The content of the files whose changes the user chose not to reload, so that the same content is not proposed again
        private readonly Dictionary<string, ObjectId> declinedContents = new(StringComparer.OrdinalIgnoreCase);
        // The content of the files the session has written, until they get another content
        private readonly Dictionary<AssetId, ObjectId> savedContents = [];
        private long lastEventTime;
        private bool processing;
        private bool disposed;

        public ExternalAssetChangeTracker([NotNull] SessionViewModel session)
            : this(session, new DirectoryWatcher())
        {
        }

        /// <summary>
        /// Watches the asset files of a session with the given watcher; the tests give one that can miss changes.
        /// </summary>
        internal ExternalAssetChangeTracker([NotNull] SessionViewModel session, [NotNull] DirectoryWatcher watcher)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));
            this.watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
            watcher.Modified += FileModified;
            watcher.ChangesMissed += FileChangesMissed;
            session.LocalPackages.CollectionChanged += LocalPackagesChanged;
            TrackPackages();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            disposed = true;
            session.LocalPackages.CollectionChanged -= LocalPackagesChanged;
            watcher.Modified -= FileModified;
            watcher.ChangesMissed -= FileChangesMissed;
            watcher.Dispose();
        }

        /// <summary>
        /// Remembers the content of the files of the given assets, which the session has just written. Their events are processed later,
        /// and the assets might have been edited again by then: without this, they would differ from their files and look changed from outside.
        /// </summary>
        /// <param name="assetItems">The assets the session has saved.</param>
        /// <remarks>This method can be called from any thread.</remarks>
        public void NotifySaved([NotNull] IEnumerable<AssetItem> assetItems)
        {
            foreach (var assetItem in assetItems)
            {
                var path = assetItem.FullPath.ToOSPath();
                if (!IsAssetFile(path))
                    continue;

                ObjectId? contentId = null;
                try
                {
                    contentId = ObjectId.FromBytes(File.ReadAllBytes(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Its event compares the file with the asset instead
                }

                lock (savedContents)
                {
                    if (contentId != null)
                        savedContents[assetItem.Id] = contentId.Value;
                    else
                        savedContents.Remove(assetItem.Id);
                }
            }
        }

        private void LocalPackagesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            TrackPackages();
        }

        // Folders are only added: the folders of a package removed from the session stay watched, which is harmless since their files
        // belong to no asset or package of the session anymore. An asset folder that does not exist yet is not watched, even once created,
        // until the packages of the session change again.
        private void TrackPackages()
        {
            foreach (var package in session.LocalPackages.Where(x => x.IsEditable))
            {
                if (package.Package.RootDirectory == null)
                    continue;

                foreach (var folder in package.Package.GetDistinctAssetFolderPaths())
                {
                    var path = folder.ToOSPath();
                    bool added;
                    lock (trackedFolders)
                        added = Directory.Exists(path) && trackedFolders.Add(path);
                    if (!added)
                        continue;

                    watcher.Track(path);
                    foreach (var file in EnumerateAssetFiles(path))
                        fileTimes.Add(file);
                }
            }
        }

        // The asset files of a folder and of its subfolders, hidden ones included, as the watcher reports them
        private static List<string> EnumerateAssetFiles(string folder)
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            try
            {
                return Directory.EnumerateFiles(folder, "*", options).Where(IsAssetFile).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The folder is being deleted, or cannot be read
                return [];
            }
        }

        private static bool IsAssetFile(string path)
        {
            var extension = Path.GetExtension(path);
            return AssetRegistry.IsAssetFileExtension(extension)
                   // Code and shaders follow their project, and packages are not assets
                   && !AssetRegistry.IsProjectAssetFileExtension(extension)
                   && !string.Equals(extension, Package.PackageFileExtension, StringComparison.OrdinalIgnoreCase);
        }

        private void FileModified(object sender, FileEvent e)
        {
            var renamedFrom = (e as FileRenameEvent)?.OldFullPath;
            var isAssetFile = IsAssetFile(e.FullPath);
            var wasAssetFile = renamedFrom != null && IsAssetFile(renamedFrom);
            if (!isAssetFile && !wasAssetFile)
                return;

            if (isAssetFile)
                fileTimes.Update(e.FullPath);
            if (wasAssetFile)
                fileTimes.Update(renamedFrom);

            lock (pendingFiles)
            {
                // A file written to a temporary file then renamed over the asset file is a change of the asset file
                if (isAssetFile)
                    pendingFiles.Add(e.FullPath);
                if (wasAssetFile)
                    pendingFiles.Add(renamedFrom);
                lastEventTime = Environment.TickCount64;
                if (processing)
                    return;
                processing = true;
            }
            ProcessPendingFiles().Forget();
        }

        private void FileChangesMissed(object sender, ChangesMissedEventArgs e)
        {
            // The watch of a folder failed (its events overflowed) and started again: the asset files created, changed or deleted
            // meanwhile are found from their last write times, and the files of the folder listed again
            List<string> folders;
            lock (trackedFolders)
                folders = trackedFolders.ToList();
            var currentFiles = new List<string>();
            foreach (var folder in folders)
            {
                if (FileWriteTimes.IsUnder(folder, e.Directory))
                    currentFiles.AddRange(EnumerateAssetFiles(folder));
                else if (FileWriteTimes.IsUnder(e.Directory, folder))
                    currentFiles.AddRange(EnumerateAssetFiles(e.Directory));
            }

            foreach (var change in fileTimes.Reconcile(e.Directory, currentFiles))
                FileModified(sender, change);
        }

        private async Task ProcessPendingFiles()
        {
            try
            {
                while (true)
                {
                    lock (pendingFiles)
                    {
                        if (disposed || pendingFiles.Count == 0)
                        {
                            processing = false;
                            return;
                        }
                    }

                    await Task.Delay(QuietDelay);
                    lock (pendingFiles)
                    {
                        if (Environment.TickCount64 - lastEventTime < QuietDelay)
                            continue;
                    }

                    await session.Dispatcher.InvokeTask(async () =>
                    {
                        // The session saves its own changes, or is being changed: the files stay pending until it is done
                        if (disposed || session.IsSaving || session.UndoRedoService.TransactionInProgress || session.UndoRedoService.UndoRedoInProgress)
                            return;

                        List<string> files;
                        lock (pendingFiles)
                        {
                            files = pendingFiles.ToList();
                            pendingFiles.Clear();
                        }
                        var assetsByPath = new Dictionary<string, AssetViewModel>(StringComparer.OrdinalIgnoreCase);
                        foreach (var asset in session.LocalPackages.Where(x => x.IsEditable).SelectMany(x => x.Assets))
                        {
                            assetsByPath.TryAdd(asset.AssetItem.FullPath.ToOSPath(), asset);
                        }
                        // The files that exist first: a file renamed or moved is then known as such when its previous path is processed
                        var movedAssets = new HashSet<AssetViewModel>();
                        foreach (var file in files.OrderBy(x => !File.Exists(x)))
                        {
                            try
                            {
                                await ProcessFile(file, assetsByPath, movedAssets);
                            }
                            catch (Exception ex)
                            {
                                Log.Error($"The change of [{file}] outside of Game Studio could not be applied.", ex);
                            }
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                lock (pendingFiles)
                {
                    processing = false;
                }
                Log.Error("The changes made to asset files outside of Game Studio could not be processed.", ex);
            }
        }

        private async Task ProcessFile(string path, IDictionary<string, AssetViewModel> assetsByPath, ISet<AssetViewModel> movedAssets)
        {
            var asset = FindAsset(assetsByPath, path);
            var content = await ReadFile(path);
            if (content == null)
            {
                // A file deleted outside of Game Studio is not deleted from the session: the deletion of an asset can need its references to be fixed
                if (asset != null && !movedAssets.Contains(asset))
                    Log.Warning($"[{asset.Url}] has been deleted outside of Game Studio. It stays in the session: delete it in Game Studio, or save to write it again.");
                declinedContents.Remove(path);
                return;
            }

            // Look again, the session might have changed while the file was read
            asset = FindAsset(assetsByPath, path);
            if (asset == null)
            {
                await AddAsset(path, assetsByPath, movedAssets);
            }
            else if (asset.Asset is not SourceCodeAsset)
            {
                // Code files are reloaded by their own editor
                await ReloadAsset(asset, path, content);
            }
        }

        [ItemCanBeNull]
        private static async Task<byte[]> ReadFile(string path)
        {
            // The program that writes the file might still have it open
            for (var attempt = 0; ; ++attempt)
            {
                try
                {
                    return await File.ReadAllBytesAsync(path);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return null;
                }
                catch (IOException) when (attempt < 10)
                {
                    await Task.Delay(100);
                }
            }
        }

        [CanBeNull]
        private AssetViewModel FindAsset(IDictionary<string, AssetViewModel> assetsByPath, string path)
        {
            var fullPath = Path.GetFullPath(path);
            if (!assetsByPath.TryGetValue(fullPath, out var asset))
                return null;

            // Check that the asset is still the one at this path, as it might have been moved or renamed in the session while the file was read
            if (session.GetAssetById(asset.Id) == asset && string.Equals(asset.AssetItem.FullPath.ToOSPath(), fullPath, StringComparison.OrdinalIgnoreCase))
                return asset;

            // Remove invalid assets from the dictionary, so that they are not found again for the same path
            assetsByPath.Remove(fullPath);
            return null;
        }

        private bool IsLastSavedContent(AssetId assetId, ObjectId contentId)
        {
            lock (savedContents)
            {
                if (!savedContents.TryGetValue(assetId, out var savedId))
                    return false;
                if (savedId == contentId)
                    return true;

                // Coming back to this content later is a change
                savedContents.Remove(assetId);
                return false;
            }
        }

        private async Task ReloadAsset([NotNull] AssetViewModel asset, string path, [NotNull] byte[] content)
        {
            // The file holds what the session has written for this asset: the edits made since then are unsaved changes, not a conflict
            var contentId = ObjectId.FromBytes(content);
            if (IsLastSavedContent(asset.Id, contentId))
            {
                declinedContents.Remove(path);
                return;
            }

            // The file holds what the session would save for this asset: it has been touched without being changed
            var logger = new LoggerResult();
            asset.PrepareSave(logger);
            if (SerializeAsSaved(asset.AssetItem, logger).AsSpan().SequenceEqual(content))
            {
                declinedContents.Remove(path);
                return;
            }

            if (declinedContents.TryGetValue(path, out var declinedId) && declinedId == contentId)
                return;

            var package = asset.AssetItem.Package;
            var assetItem = await Task.Run(() => package.LoadAssetFromFile(asset.AssetItem.FullPath, Log));
            if (assetItem == null || session.GetAssetById(asset.Id) != asset)
                return;

            if (assetItem.Asset.Id != asset.Id || assetItem.Asset.GetType() != asset.AssetType)
            {
                Log.Warning($"[{asset.Url}] has been changed outside of Game Studio into another asset (identifier or type). Close and open the project again to load it.");
                return;
            }

            if (asset.IsDirty)
            {
                var message = string.Format(Tr._p("Message", "{0} has been changed outside of Game Studio, and has unsaved changes here.\r\n\r\nDo you want to reload it from the disk and lose these changes? If you keep them, saving overwrites the changes made outside of Game Studio."), asset.Url);
                var buttons = DialogButtons.Create([Tr._p("Button", "Reload"), Tr._p("Button", "Keep my changes")], 1, 2);
                var result = await session.Dialogs.MessageBoxAsync(message, buttons, MessageBoxImage.Warning);
                if (result != 1)
                {
                    declinedContents[path] = contentId;
                    return;
                }

                // The asset might have changed or been removed while the question was asked
                if (session.GetAssetById(asset.Id) != asset)
                    return;
            }

            declinedContents.Remove(path);

            var undoRedoService = session.UndoRedoService;
            using (var transaction = undoRedoService.CreateTransaction())
            {
                ReplaceAssetContent(asset, assetItem.Asset, assetItem.YamlMetadata);
                undoRedoService.SetName(transaction, $"Reload {asset.Url} changed outside of Game Studio");
            }
            // The reloaded asset is what the file holds: it is clean, and undoing the reload makes it dirty
            undoRedoService.NotifySave(asset);
            Log.Info($"[{asset.Url}] has been reloaded: it has been changed outside of Game Studio.");
        }

        /// <summary>
        /// Replaces the content of an asset with the given one, in the transaction of the caller: undoing it brings back the previous
        /// content, and the asset is dirty until the session saves it. The assets deriving from it take the new content of their base.
        /// </summary>
        /// <param name="asset">The asset whose content is replaced.</param>
        /// <param name="newAsset">The new content, with the same identifier and type.</param>
        /// <param name="yamlMetadata">The Yaml metadata (overrides...) of the new content.</param>
        internal void ReplaceAssetContent([NotNull] AssetViewModel asset, [NotNull] Asset newAsset, AttachedYamlAssetMetadata yamlMetadata)
        {
            // The previous asset comes back on undo with its own Yaml metadata, as it would be saved
            var logger = new LoggerResult();
            asset.PrepareSave(logger);
            var previousAsset = asset.Asset;
            var previousYamlMetadata = new AttachedYamlAssetMetadata();
            asset.AssetItem.YamlMetadata.CopyInto(previousYamlMetadata);

            var undoRedoService = session.UndoRedoService;
            using (session.CreateAssetFixupContext())
            {
                var changedDerivedAssets = ReplaceAsset(asset, newAsset, yamlMetadata);
                undoRedoService.PushOperation(new ReloadAssetOperation(this, asset, previousAsset, previousYamlMetadata, newAsset, yamlMetadata));
                // The assets deriving from it differ from their files now, as when it is edited in Game Studio
                if (changedDerivedAssets.Count > 0)
                    undoRedoService.PushOperation(new EmptyDirtyingOperation(changedDerivedAssets.SelectMany(x => x.Dirtiables).Distinct()));
            }
        }

        /// <summary>
        /// Gets the content the session writes when it saves the asset: its paths are absolute in memory, relative in its file.
        /// </summary>
        [NotNull]
        internal static byte[] SerializeAsSaved([NotNull] AssetItem assetItem, ILogger logger)
        {
            AssetAnalysis.ConvertUPaths(assetItem, UPathType.Relative);
            try
            {
                using var stream = new MemoryStream();
                AssetFileSerializer.Save(stream, assetItem.Asset, assetItem.YamlMetadata, logger, assetItem.Package?.Container?.AssetNamespace);
                return stream.ToArray();
            }
            finally
            {
                AssetAnalysis.ConvertUPaths(assetItem, UPathType.Absolute);
            }
        }

        // Returns the assets deriving from the asset whose content has changed with it
        private IReadOnlyCollection<AssetViewModel> ReplaceAsset([NotNull] AssetViewModel asset, [NotNull] Asset newAsset, AttachedYamlAssetMetadata yamlMetadata)
        {
            IReadOnlyCollection<AssetViewModel> changedDerivedAssets = [];
            // An open editor works on the asset being replaced: it is opened again on the new one, in its tab
            var editorsManager = session.ServiceProvider.TryGet<IAssetEditorsManager>();
            if (editorsManager != null)
                editorsManager.ReopenAssetEditorAsync(asset, () => changedDerivedAssets = ReplaceAssetInSession(asset, newAsset, yamlMetadata)).Forget();
            else
                changedDerivedAssets = ReplaceAssetInSession(asset, newAsset, yamlMetadata);
            return changedDerivedAssets;
        }

        private IReadOnlyCollection<AssetViewModel> ReplaceAssetInSession([NotNull] AssetViewModel asset, [NotNull] Asset newAsset, AttachedYamlAssetMetadata yamlMetadata)
        {
            var logger = new LoggerResult();
            asset.UpdateAsset(newAsset, yamlMetadata, logger);
            logger.Messages.Where(x => x.IsAtLeast(LogMessageType.Warning)).ForEach(x => Log.Log(x));

            // The assets deriving from this one link to its nodes. Changes are not propagated from a base in the fixup context:
            // each derived asset that changes is a base whose own derived assets are updated in turn (nested prefabs)
            var changedDerivedAssets = new HashSet<AssetViewModel>();
            var changedAssets = new Queue<AssetViewModel>([asset]);
            while (changedAssets.TryDequeue(out var changedAsset))
            {
                var referencers = session.DependencyManager.ComputeDependencies(changedAsset.Id, AssetDependencySearchOptions.In, ContentLinkType.Reference)?.LinksIn ?? [];
                foreach (var referencer in referencers.Select(x => session.GetAssetById(x.Item.Id)).NotNull().Where(x => x != asset))
                {
                    if (referencer.PropertyGraph != null && referencer.DerivesFrom(changedAsset.Id) && UpdateFromBases(referencer) && changedDerivedAssets.Add(referencer))
                    {
                        changedAssets.Enqueue(referencer);
                    }
                }
            }

            session.NotifyAssetPropertiesChanged([asset]);
            session.ActiveProperties.RefreshSelectedPropertiesAsync().Forget();
            return changedDerivedAssets;
        }

        // Links the asset to the nodes of its bases again and takes their values. Returns whether its content has changed.
        private static bool UpdateFromBases([NotNull] AssetViewModel asset)
        {
            var changed = false;
            void OnChanged(object sender, EventArgs e) => changed = true;

            asset.PropertyGraph.Changed += OnChanged;
            asset.PropertyGraph.ItemChanged += OnChanged;
            try
            {
                asset.PropertyGraph.RefreshBase();
                asset.PropertyGraph.ReconcileWithBase();
            }
            finally
            {
                asset.PropertyGraph.Changed -= OnChanged;
                asset.PropertyGraph.ItemChanged -= OnChanged;
            }
            return changed;
        }

        /// <summary>
        /// Adds to the session the assets of files that the editor has just written, without waiting for the watcher, which then finds nothing to change.
        /// </summary>
        /// <param name="files">The full paths of the files.</param>
        /// <returns>What became of each file, in the order of <paramref name="files"/>. A file that is already an asset of the session gives this asset.</returns>
        /// <remarks>This method must be called from the UI thread.</remarks>
        [ItemNotNull]
        public async Task<IReadOnlyList<AddedAssetFile>> AddFiles([NotNull] IReadOnlyCollection<string> files)
        {
            var results = new Dictionary<string, AddedAssetFile>();
            var newFiles = new List<NewAssetFile>();
            foreach (var file in files.Distinct())
            {
                var package = FindPackage(file);
                if (package == null)
                {
                    results[file] = new AddedAssetFile(file, null, $"[{file}] is not in an asset folder of an editable package.");
                    continue;
                }

                var logger = new LoggerResult();
                var assetItem = await LoadAsset(package, file, logger);
                if (assetItem != null)
                {
                    newFiles.Add(new NewAssetFile(file, package, assetItem));
                    continue;
                }
                var errors = logger.Messages.Where(x => x.IsAtLeast(LogMessageType.Error)).Select(x => x.Text).ToList();
                results[file] = new AddedAssetFile(file, null, errors.Count > 0 ? string.Join(Environment.NewLine, errors) : $"[{file}] could not be read as an asset.");
            }

            // The session does not change from here: nothing is awaited
            var addedAssets = new List<AssetViewModel>();
            foreach (var (file, package, assetItem) in SortBasesFirst(newFiles))
            {
                var asset = FindAssetOfFile(assetItem);
                string error = null;
                if (asset == null)
                {
                    error = GetConflict(package, assetItem);
                    if (error == null)
                    {
                        try
                        {
                            asset = CreateAsset(package, assetItem);
                            addedAssets.Add(asset);
                        }
                        catch (Exception ex)
                        {
                            error = ex.Message;
                            Log.Error($"[{file}] could not be added to the session.", ex);
                        }
                    }
                }
                results[file] = new AddedAssetFile(file, asset, error);
            }

            NotifySaved(addedAssets.Select(x => x.AssetItem));
            if (addedAssets.Count > 0)
                session.NotifyAssetPropertiesChanged(addedAssets);
            return files.Select(x => results[x]).ToList();
        }

        private async Task AddAsset(string path, IDictionary<string, AssetViewModel> assetsByPath, ISet<AssetViewModel> movedAssets)
        {
            var package = FindPackage(path);
            if (package == null)
                return;

            var assetItem = await LoadAsset(package, path, Log);
            if (assetItem == null || FindAsset(assetsByPath, path) != null)
                return;

            // The editor has added its own file while this one was read
            var existing = FindAssetOfFile(assetItem);
            if (existing != null)
            {
                assetsByPath[existing.AssetItem.FullPath.ToOSPath()] = existing;
                return;
            }

            existing = session.GetAssetById(assetItem.Id);
            if (existing != null && !File.Exists(existing.AssetItem.FullPath.ToOSPath()))
            {
                // Its file has been renamed or moved, by a switch of branch for instance. Not followed in the session (yet): it keeps
                // the asset at its location, where a save writes it again, giving two files with the same identifier
                movedAssets.Add(existing);
                Log.Warning($"[{existing.Url}] has been renamed or moved to [{assetItem.FullPath}] outside of Game Studio. Close and open the project again to take it into account: until then, saving changes to it writes it again at its previous location.");
                return;
            }
            var conflict = GetConflict(package, assetItem);
            if (conflict != null)
            {
                Log.Error($"[{assetItem.FullPath}] has been added outside of Game Studio, but it is not added to the session: {conflict}");
                return;
            }

            var asset = CreateAsset(package, assetItem);
            assetsByPath[asset.AssetItem.FullPath.ToOSPath()] = asset;

            // Builds its thumbnail, as for an asset created in Game Studio
            session.NotifyAssetPropertiesChanged([asset]);
            Log.Info($"[{assetItem.Location}] has been added: its file has been created outside of Game Studio.");
        }

        // The editable package that has the file in one of its asset folders
        [CanBeNull]
        private PackageViewModel FindPackage(string path)
        {
            return session.LocalPackages.Where(x => x.IsEditable)
                .FirstOrDefault(x => x.Package.RootDirectory != null && x.Package.GetDistinctAssetFolderPaths().Any(f => f.Contains(new UFile(path))));
        }

        [ItemCanBeNull]
        private static Task<AssetItem> LoadAsset([NotNull] PackageViewModel package, string path, ILogger logger)
        {
            var assetFolder = package.Package.GetDistinctAssetFolderPaths().First(x => x.Contains(new UFile(path)));
            var filePath = new UFile(GetActualCase(assetFolder.ToOSPath(), path));
            return Task.Run(() => package.Package.LoadAssetFromFile(filePath, logger));
        }

        // The asset of the session that has the identifier and the file of the given one
        [CanBeNull]
        private AssetViewModel FindAssetOfFile([NotNull] AssetItem assetItem)
        {
            var asset = session.GetAssetById(assetItem.Id);
            return asset != null && string.Equals(asset.AssetItem.FullPath.ToOSPath(), assetItem.FullPath.ToOSPath(), StringComparison.OrdinalIgnoreCase) ? asset : null;
        }

        // Why the asset of a new file cannot be in the session, or null
        [CanBeNull]
        private string GetConflict([NotNull] PackageViewModel package, [NotNull] AssetItem assetItem)
        {
            var existing = session.GetAssetById(assetItem.Id);
            if (existing != null)
                return $"it has the same identifier as [{existing.Url}].";
            existing = package.Assets.FirstOrDefault(x => string.Equals(x.Url, assetItem.Location, StringComparison.OrdinalIgnoreCase));
            return existing != null ? $"[{existing.Url}] has the same location." : null;
        }

        // The asset is what the file holds: it is not an undoable creation
        [NotNull]
        private static AssetViewModel CreateAsset([NotNull] PackageViewModel package, [NotNull] AssetItem assetItem)
        {
            var directory = package.GetOrCreateAssetDirectory(package.GetDisplayDirectory(assetItem.Location), false);
            var logger = new LoggerResult();
            var asset = package.CreateAsset(directory, assetItem, false, logger);
            logger.Messages.Where(x => x.IsAtLeast(LogMessageType.Warning)).ForEach(x => Log.Log(x));
            package.Package.Session.RecordSavedAsset(asset.AssetItem);
            return asset;
        }

        // An asset links to the nodes of its bases (its archetype, the prefabs of its parts) when it is created: they are created before it
        private static List<NewAssetFile> SortBasesFirst([NotNull] IReadOnlyCollection<NewAssetFile> files)
        {
            var filesById = files.DistinctBy(x => x.AssetItem.Id).ToDictionary(x => x.AssetItem.Id);
            var visited = new HashSet<NewAssetFile>();
            var result = new List<NewAssetFile>(files.Count);
            files.ForEach(Visit);
            return result;

            void Visit(NewAssetFile file)
            {
                if (!visited.Add(file))
                    return;
                foreach (var baseId in GetBases(file.AssetItem.Asset))
                {
                    if (filesById.TryGetValue(baseId, out var baseFile))
                        Visit(baseFile);
                }
                result.Add(file);
            }
        }

        private static IEnumerable<AssetId> GetBases([NotNull] Asset asset)
        {
            var bases = new HashSet<AssetId>();
            if (asset.Archetype != null)
                bases.Add(asset.Archetype.Id);
            if (asset is IAssetComposite composite)
                bases.UnionWith(composite.CollectParts().Where(x => x.Base != null).Select(x => x.Base.BasePartAsset.Id));
            return bases;
        }

        // The directory watcher reports lower-cased paths: the file system gives back the actual case of each part below the asset folder
        private static string GetActualCase(string assetFolder, string path)
        {
            var result = assetFolder;
            foreach (var part in Path.GetRelativePath(assetFolder, path).Split(Path.DirectorySeparatorChar))
            {
                result = Directory.EnumerateFileSystemEntries(result, part).FirstOrDefault() ?? Path.Combine(result, part);
            }
            return result;
        }

        /// <summary>
        /// The asset read from a new file, to add to the package.
        /// </summary>
        private sealed record NewAssetFile(string Path, PackageViewModel Package, AssetItem AssetItem);

        /// <summary>
        /// The reload of an asset from its file. It replaces the asset as a whole, so that undoing it brings back the previous asset.
        /// </summary>
        private sealed class ReloadAssetOperation : DirtyingOperation
        {
            private ExternalAssetChangeTracker tracker;
            private AssetViewModel asset;
            private Asset previousAsset;
            private AttachedYamlAssetMetadata previousYamlMetadata;
            private Asset newAsset;
            private AttachedYamlAssetMetadata newYamlMetadata;

            public ReloadAssetOperation(ExternalAssetChangeTracker tracker, AssetViewModel asset, Asset previousAsset, AttachedYamlAssetMetadata previousYamlMetadata, Asset newAsset, AttachedYamlAssetMetadata newYamlMetadata)
                : base([asset])
            {
                this.tracker = tracker;
                this.asset = asset;
                this.previousAsset = previousAsset;
                this.previousYamlMetadata = previousYamlMetadata;
                this.newAsset = newAsset;
                this.newYamlMetadata = newYamlMetadata;
            }

            protected override void FreezeContent()
            {
                tracker = null;
                asset = null;
                previousAsset = null;
                previousYamlMetadata = null;
                newAsset = null;
                newYamlMetadata = null;
            }

            protected override void Undo()
            {
                tracker.ReplaceAsset(asset, previousAsset, previousYamlMetadata);
            }

            protected override void Redo()
            {
                tracker.ReplaceAsset(asset, newAsset, newYamlMetadata);
            }
        }
    }
}
