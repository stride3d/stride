// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable
using System.Collections.Generic;
using System.Threading.Tasks;
using Stride.Core.Assets.Tracking;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Storage;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Dirtiables;
using Stride.Core.Presentation.ViewModels;

namespace Stride.Core.Assets.Presentation.ViewModels
{
    public class AssetSourcesViewModel : DispatcherViewModel
    {
        private readonly AssetViewModel asset;
        private IReadOnlyDictionary<UFile, ObjectId> updatedHashes;
        private readonly HashSet<UFile> currentSourceFiles = new HashSet<UFile>();
        private bool needUpdateFromSource;
        private bool updatingFromSource;

        public AssetSourcesViewModel(AssetViewModel asset) : base(asset.SafeArgument(nameof(asset)).ServiceProvider)
        {
            this.asset = asset;
            UpdateFromSourceCommand = new AnonymousTaskCommand(ServiceProvider, UpdateAssetFromSource);
            updatedHashes = SourceHashesHelper.GetAllHashes(asset.Asset);
            currentSourceFiles.AddRange(updatedHashes.Keys);
        }

        /// <summary>
        /// Gets or sets whether the asset related to this view model needs to be updated from its source files.
        /// </summary>
        public bool NeedUpdateFromSource { get { return needUpdateFromSource; } private set { SetValue(ref needUpdateFromSource, value); } }

        public ICommandBase UpdateFromSourceCommand { get; }

        /// <summary>
        /// Takes the source hashes of the asset again, after it has been replaced by another instance. The source tracker
        /// then reports whether its source files changed, as for a new asset.
        /// </summary>
        internal void OnAssetReplaced()
        {
            updatedHashes = SourceHashesHelper.GetAllHashes(asset.Asset);
            currentSourceFiles.Clear();
            currentSourceFiles.AddRange(updatedHashes.Keys);
        }

        internal void UpdateUsedHashes(IReadOnlyList<UFile> files)
        {
            currentSourceFiles.Clear();
            currentSourceFiles.AddRange(files);
            ComputeNeedUpdateFromSource();
        }

        internal void ComputeNeedUpdateFromSource()
        {
            var result = false;
            foreach (var file in currentSourceFiles)
            {
                ObjectId hash;
                if (!updatedHashes.TryGetValue(file, out hash))
                {
                    result = true;
                    break;
                }

                var latestHash = asset.Session.SourceTracker.GetCurrentHash(file);
                if (hash != latestHash)
                {
                    result = true;
                    break;
                }
            }

            var notifyTracker = NeedUpdateFromSource != result;

            NeedUpdateFromSource = result;

            if (notifyTracker)
                asset.Session.SourceTracker?.UpdateAssetStatus(asset);
        }

        /// <summary>
        /// Reads the source files of the asset, and returns the change that updates the asset and its source hashes from them.
        /// </summary>
        /// <remarks>
        /// The change pushes undo operations: run it in a transaction.
        /// </remarks>
        public async Task<Action> PrepareUpdateFromSource(LoggerResult logger)
        {
            var updateAsset = await asset.PrepareUpdateFromSource(logger);
            return () =>
            {
                updateAsset?.Invoke();
                UpdateHashes();
            };
        }

        private void UpdateHashes()
        {
            var oldHashes = new Dictionary<UFile, ObjectId>((Dictionary<UFile, ObjectId>)updatedHashes);
            var newHashes = new Dictionary<UFile, ObjectId>();
            foreach (var file in currentSourceFiles)
            {
                var hash = asset.Session.SourceTracker.GetCurrentHash(file);
                newHashes[file] = hash;
            }
            // Add an operation to update hashes in the SourceHashHelper
            var operation = new AnonymousDirtyingOperation(asset.Dirtiables,
                () =>
                {
                    SourceHashesHelper.UpdateHashes(asset.Asset, oldHashes);
                    updatedHashes = oldHashes;
                    ComputeNeedUpdateFromSource();
                },
                () =>
                {
                    SourceHashesHelper.UpdateHashes(asset.Asset, newHashes);
                    updatedHashes = newHashes;
                    ComputeNeedUpdateFromSource();
                });
            asset.UndoRedoService.PushOperation(operation);

            updatedHashes = newHashes;
            SourceHashesHelper.UpdateHashes(asset.Asset, updatedHashes);

            NeedUpdateFromSource = false;
            asset.Session.SourceTracker?.UpdateAssetStatus(asset);
        }

        private async Task UpdateAssetFromSource()
        {
            if (updatingFromSource)
                return;

            updatingFromSource = true;
            try
            {
                // The tracker of the session shows the progress window of the update
                var tracker = asset.Session.SourceTracker;
                if (tracker != null)
                {
                    await tracker.UpdateAssetsFromSourceAsync([asset]);
                }
                else
                {
                    var update = await PrepareUpdateFromSource(new LoggerResult());
                    using var transaction = asset.UndoRedoService.CreateTransaction();
                    update();
                    asset.UndoRedoService.SetName(transaction, $"Update [{asset.Url}] from its source(s)");
                }
            }
            finally
            {
                updatingFromSource = false;
            }
        }
    }
}
