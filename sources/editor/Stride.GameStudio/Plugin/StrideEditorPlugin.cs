// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Storage;
using Stride.Editor;
using Stride.Editor.Annotations;
using Stride.Editor.Build;
using Stride.Editor.Preview;
using Stride.Editor.Thumbnails;
using Stride.GameStudio.Debugging;
using Stride.GameStudio.Helpers;
using Stride.GameStudio.ViewModels;

namespace Stride.GameStudio.Plugin
{
    internal sealed class StrideEditorPlugin : StrideAssetsPlugin
    {
        public bool EnableThumbnailService { get; set; } = true;

        protected override void Initialize(ILogger logger)
        {
        }

        public override void InitializeSession(SessionViewModel session)
        {
            var fallbackDirectory = UPath.Combine(EditorSettings.FallbackBuildCacheDirectory, new UDirectory(StrideGameStudio.EditorName));
            var buildDirectory = fallbackDirectory;
            try
            {
                var currentPackage = (session.CurrentProject ?? session.LocalPackages.FirstOrDefault())?.Package;
                if (currentPackage != null)
                {
                    // Editor build DB lives under the shared game library (the package that owns
                    // GameSettings), not the startup platform head — so adding/removing/regenerating a
                    // head can't relocate or corrupt it. FindAsset resolves through dependencies, so
                    // from a head this lands on its game library; falls back to the current package.
                    var buildPackage = currentPackage.FindAsset(Stride.Assets.GameSettingsAsset.GameSettingsLocation)?.Package ?? currentPackage;
                    buildDirectory = new UFile($"{buildPackage.FullPath.GetFullDirectory()}\\obj\\stride\\assetbuild\\data").ToOSPath();
                }

                // Attempt to create the directory to ensure it is valid.
                if (!Directory.Exists(buildDirectory))
                    Directory.CreateDirectory(buildDirectory);
            }
            catch (Exception)
            {
                buildDirectory = fallbackDirectory;
            }

            // Reclaim stale cache entries before the builder opens the DB (nothing holds it yet, so no coordination needed).
            CollectBuildCache(buildDirectory);

            var pluginService = session.ServiceProvider.Get<IAssetsPluginService>();
            var previewFactories = new Dictionary<Type, AssetPreviewFactory>();
            foreach (var stridePlugin in pluginService.Plugins.OfType<StrideAssetsPlugin>())
            {
                var pluginTypes = stridePlugin.GetType().Assembly.GetTypes();
                foreach (var type in pluginTypes)
                {
                    var localType = type;
                    if (typeof(IAssetPreview).IsAssignableFrom(type))
                    {
                        var previewAttribute = type.GetCustomAttribute<AssetPreviewAttribute>();
                        if (previewAttribute != null)
                        {
                            previewFactories.Add(previewAttribute.AssetType, (builder, game, asset) => (IAssetPreview)Activator.CreateInstance(localType));
                        }
                    }
                }
            }

            var settingsProvider = new GameSettingsProviderService(session);
            session.ServiceProvider.RegisterService(settingsProvider);

            var builderService = new GameStudioBuilderService(session, settingsProvider, buildDirectory);
            session.ServiceProvider.RegisterService(builderService);
            session.ServiceProvider.RegisterService(builderService.Database); // TODO: this should be removed, the AssetBuilderService is reachable from anywhere now

            var previewService = new GameStudioPreviewService(session);
            previewService.RegisterAssetPreviewFactories(previewFactories);
            session.ServiceProvider.RegisterService(previewService);

            if (EnableThumbnailService)
            {
                var thumbnailService = new GameStudioThumbnailService(session, settingsProvider, builderService);
                session.ServiceProvider.RegisterService(thumbnailService);
            }

            var strideDebugService = new StrideDebugService(session.ServiceProvider);
            session.ServiceProvider.RegisterService(strideDebugService);

            GameStudioViewModel.GameStudio.Preview = new PreviewViewModel(session);
            GameStudioViewModel.GameStudio.Debugging = new DebuggingViewModel(GameStudioViewModel.GameStudio, strideDebugService);
        }

        /// <summary>Delete cache blobs unused longer than this (Y). Must stay above <see cref="FileOdbBackend.TouchThrottle"/> (X).</summary>
        private static readonly TimeSpan EvictionAge = TimeSpan.FromDays(14);

        /// <summary>Run the sweep at most this often across launches, tracked via the marker file's mtime.</summary>
        private static readonly TimeSpan GcInterval = TimeSpan.FromHours(24);

        /// <summary>
        /// Startup GC for the shared asset-build cache. A blob survives if either source keeps it live:
        /// <list type="bullet">
        /// <item>fresh mtime — the editor touches its working set on hit and re-touches it (<see cref="ObjectDatabase.Touch"/>);</item>
        /// <item>listed in a current config's <c>index.&lt;config&gt;.closure</c> — each CLI/head build writes its full
        /// reachable set (command entries + output blobs), dated by the file's mtime.</item>
        /// </list>
        /// Everything else is deleted: content past <see cref="EvictionAge"/> unreferenced by a fresh index/closure,
        /// and stale configs' index/closure files. Marker-gated to once per <see cref="GcInterval"/>, age-only, best-effort.
        /// </summary>
        internal static void CollectBuildCache(string buildDirectory)
        {
            try
            {
                if (!Directory.Exists(buildDirectory))
                    return;

                var marker = Path.Combine(buildDirectory, "gc.stamp");
                if (File.Exists(marker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < GcInterval)
                    return;

                // The content store lives under db/; blobs + command entries are in its 2-hex-char subdirs.
                // bundles/, tmp/ and the index files (all also under db/) fall outside those, so they're skipped.
                var contentRoot = Path.Combine(buildDirectory, "db");
                if (!Directory.Exists(contentRoot))
                    return;

                // Y >= X floor: a live file's mtime is at most X stale (touch throttle), so never evict within X.
                var age = EvictionAge > FileOdbBackend.TouchThrottle ? EvictionAge : FileOdbBackend.TouchThrottle;
                var cutoff = DateTime.UtcNow - age;

                // Keep blobs referenced by a still-current index/closure; superseded/orphaned blobs (in
                // none) are left to age out below.
                var referenced = CollectReferencedBlobs(contentRoot, cutoff);

                foreach (var dir in Directory.EnumerateDirectories(contentRoot))
                {
                    if (Path.GetFileName(dir).Length != 2)
                        continue;

                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        if (referenced.Contains(file))
                            continue;

                        try
                        {
                            if (File.GetLastWriteTimeUtc(file) < cutoff)
                                File.Delete(file);
                        }
                        catch (IOException) { }               // in use / racing another process — skip
                        catch (UnauthorizedAccessException) { }
                    }
                }

                File.WriteAllText(marker, string.Empty);
            }
            catch (Exception)
            {
                // Best-effort reclaim; a failure here must not stop the session from opening.
            }
        }

        /// <summary>
        /// Reads the index/closure files at the content-store root and returns the absolute blob paths they
        /// reference (reconstructed via the db/&lt;id[0..1]&gt;/&lt;id[2..]&gt; layout), only the last one for a url
        /// an index lists several times. A per-config
        /// <c>index.*</c> carries its build time in its mtime: once older than <paramref name="cutoff"/> the
        /// config is stale, so its index/closure files are deleted and their blobs left to age out below.
        /// </summary>
        private static HashSet<string> CollectReferencedBlobs(string contentRoot, DateTime cutoff)
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var indexFile in Directory.EnumerateFiles(contentRoot))
            {
                // A side lock file looks stale because it is never written. Keep it so concurrent writers share the same lock.
                if (indexFile.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    if (Path.GetFileName(indexFile).StartsWith("index.", StringComparison.OrdinalIgnoreCase)
                        && File.GetLastWriteTimeUtc(indexFile) < cutoff)
                    {
                        File.Delete(indexFile);
                        continue;
                    }

                    // A closure line is the id alone; an index line is "<url> <id>", and the url can hold spaces.
                    // An index that is only appended to, such as index.effects, can list a url again: its last id wins.
                    var lastIdOfUrl = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var raw in File.ReadLines(indexFile))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0 || line[0] == '#')
                            continue;

                        var separator = line.LastIndexOfAny([' ', '\t']);
                        if (separator < 0)
                            AddReferenced(line);
                        else
                            lastIdOfUrl[line[..separator].TrimEnd()] = line[(separator + 1)..];
                    }

                    foreach (var id in lastIdOfUrl.Values)
                        AddReferenced(id);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return referenced;

            void AddReferenced(string id)
            {
                if (id.Length == 32)
                    referenced.Add(Path.Combine(contentRoot, id[..2], id[2..]));
            }
        }

        public override void RegisterAssetPreviewViewTypes(IDictionary<Type, Type> assetPreviewViewTypes)
        {
            // nothing for now
        }
    }
}
