// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Stride.Core.Assets;
using Stride.Core.Assets.Selectors;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Core.Storage;

namespace Stride.AssetCompiler
{
    /// <summary>
    /// Class that will help generate package bundles.
    /// </summary>
    class BundlePacker
    {
        /// <summary>
        /// Builds bundles. It will automatically analyze assets and chunks to determine dependencies and what should be embedded in which bundle.
        /// Bundle descriptions will be loaded from <see cref="Package.Bundles" /> provided by the <see cref="packageSession" />, and copied to <see cref="outputDirectory" />.
        /// </summary>
        /// <param name="logger">The builder logger.</param>
        /// <param name="packageSession">The project session.</param>
        /// <param name="rootPackage">The root package.</param>
        /// <param name="indexName">Name of the index file.</param>
        /// <param name="outputDirectory">The output directory.</param>
        /// <param name="disableCompressionIds">The object id that should be kept uncompressed in the bundle (everything else will be compressed using LZ4).</param>
        /// <param name="useIncrementalBundles">Specifies if incremental bundles should be used, or writing a complete new one.</param>
        /// <exception cref="System.InvalidOperationException">
        /// </exception>
        public void Build(Logger logger, PackageSession packageSession, Package rootPackage, string indexName, string outputDirectory, ISet<ObjectId> disableCompressionIds, bool useIncrementalBundles, List<string> bundleFiles)
        {
            if (logger == null) throw new ArgumentNullException("logger");
            if (packageSession == null) throw new ArgumentNullException("packageSession");
            if (indexName == null) throw new ArgumentNullException("indexName");
            if (outputDirectory == null) throw new ArgumentNullException("outputDirectory");
            if (disableCompressionIds == null) throw new ArgumentNullException("disableCompressionIds");

            var clock = Stopwatch.StartNew();
            var writtenBundles = 0;
            long writtenBytes = 0;

            // Load index maps and mount databases
            using (var objDatabase = new ObjectDatabase(VirtualFileSystem.ApplicationDatabasePath, indexName, null, false))
            {

                logger.Verbose("Bundles: scanning the assets and their dependencies");

                // Prepare list of bundles gathered from all projects
                var bundles = new List<Bundle>();

                var assetNamespaces = new HashSet<string>(
                    packageSession.Packages.Select(p => p.Container.AssetNamespace).Where(ns => ns != null),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var project in packageSession.Packages)
                {
                    // Anchored selector patterns are authored package-relative; root them like the
                    // package's URLs (unanchored gitignore patterns match at any segment already).
                    // A pattern already qualified with a session namespace is left as-is: it anchors
                    // at that package, and the transform stays idempotent.
                    if (project.Container.AssetNamespace is { } assetNamespace)
                    {
                        foreach (var pathSelector in project.Bundles.SelectMany(b => b.Selectors).OfType<PathSelector>())
                        {
                            for (int i = 0; i < pathSelector.Paths.Count; i++)
                            {
                                var path = pathSelector.Paths[i];
                                if (path.StartsWith('/') && !assetNamespaces.Contains(FirstSegment(path)))
                                    pathSelector.Paths[i] = "/" + assetNamespace + path;
                            }
                        }
                    }
                    bundles.AddRange(project.Bundles);
                }

                var databaseFileProvider = new DatabaseFileProvider(objDatabase.ContentIndexMap, objDatabase);

                // Fail early with a clear error if any reference was left bare instead of rooted.
                ValidateReferenceRooting(logger, databaseFileProvider, assetNamespaces);

                // Pass1: Create ResolvedBundle from user Bundle
                var resolvedBundles = new Dictionary<string, ResolvedBundle>();
                foreach (var bundle in bundles)
                {
                    if (resolvedBundles.ContainsKey(bundle.Name))
                    {
                        throw new InvalidOperationException(string.Format("Two bundles with name {0} found", bundle.Name));
                    }

                    resolvedBundles.Add(bundle.Name, new ResolvedBundle(bundle));
                }

                // Pass2: Enumerate all assets which directly or indirectly belong to an bundle
                var bundleAssets = new HashSet<string>();

                foreach (var bundle in resolvedBundles)
                {
                    // For each project, we apply asset selectors of current bundle
                    // This will give us a list of "root assets".
                    foreach (var assetSelector in bundle.Value.Source.Selectors)
                    {
                        foreach (var assetLocation in assetSelector.Select(packageSession, objDatabase.ContentIndexMap))
                        {
                            bundle.Value.AssetUrls.Add(assetLocation);
                        }
                    }

                    // Compute asset dependencies, and fill bundleAssets with list of all assets contained in bundles (directly or indirectly).
                    foreach (var assetUrl in bundle.Value.AssetUrls)
                    {
                        CollectReferences(databaseFileProvider, bundle.Value.Source, bundleAssets, assetUrl, referencedBy: null);
                    }
                }

                // Pass3: Create a default bundle that contains all assets not contained in any bundle (directly or indirectly)
                var defaultBundle = new Bundle { Name = "default" };
                var resolvedDefaultBundle = new ResolvedBundle(defaultBundle);
                bundles.Add(defaultBundle);
                resolvedBundles.Add(defaultBundle.Name, resolvedDefaultBundle);
                foreach (var asset in objDatabase.ContentIndexMap.GetMergedIdMap())
                {
                    if (!bundleAssets.Contains(asset.Key))
                    {
                        resolvedDefaultBundle.AssetUrls.Add(asset.Key);
                    }
                }

                // Pass4: Resolve dependencies
                foreach (var bundle in resolvedBundles)
                {
                    // Every bundle depends implicitely on default bundle
                    if (bundle.Key != "default")
                    {
                        bundle.Value.Dependencies.Add(resolvedBundles["default"]);
                    }

                    // Add other explicit dependencies
                    foreach (var dependencyName in bundle.Value.Source.Dependencies)
                    {
                        ResolvedBundle dependency;
                        if (!resolvedBundles.TryGetValue(dependencyName, out dependency))
                            throw new InvalidOperationException(string.Format("Could not find dependency {0} when processing bundle {1}", dependencyName, bundle.Value.Name));

                        bundle.Value.Dependencies.Add(dependency);
                    }
                }

                logger.Verbose("Bundles: assigning the assets to bundles");

                // Pass5: Topological sort (a.k.a. build order)
                // If there is a cyclic dependency, an exception will be thrown.
                var sortedBundles = TopologicalSort(resolvedBundles.Values, assetBundle => assetBundle.Dependencies);

                // Pass6: Find which ObjectId belongs to which bundle
                foreach (var bundle in sortedBundles)
                {
                    // Add objects created by dependencies
                    foreach (var dep in bundle.Dependencies)
                    {
                        // ObjectIds
                        bundle.DependencyObjectIds.UnionWith(dep.DependencyObjectIds);
                        bundle.DependencyObjectIds.UnionWith(dep.ObjectIds);

                        // IndexMap
                        foreach (var asset in dep.DependencyIndexMap.Concat(dep.IndexMap))
                        {
                            bundle.DependencyIndexMap.TryAdd(asset.Key, asset.Value);
                        }
                    }

                    // Collect assets (object ids and partial index map) from given asset urls
                    // Those not present in dependencies will be added to this bundle
                    foreach (var assetUrl in bundle.AssetUrls)
                    {
                        CollectBundle(databaseFileProvider, bundle, assetUrl, referencedBy: null);
                    }
                }

                logger.Verbose("Bundles: compressing and saving");
                // A bundle that didn't change isn't written again (CreateBundle): the files written from now on are the new ones
                var writeStart = DateTime.UtcNow;

                var vfsToDisposeList = new List<IVirtualFileProvider>();
                // Mount VFS for output database (currently disabled because already done in ProjectBuilder.CopyBuildToOutput)
                using (var provider = VirtualFileSystem.MountFileSystem("/data_output", outputDirectory))
                {
                    VirtualFileSystem.CreateDirectory("/data_output/db");

                    // Mount output database and delete previous bundles that shouldn't exist anymore (others should be overwritten)
                    using (var outputDatabase = new ObjectDatabase("/data_output/db", VirtualFileSystem.ApplicationDatabaseIndexName, loadDefaultBundle: false))
                    {
                        try
                        {
                            outputDatabase.LoadBundle("default").GetAwaiter().GetResult();
                        }
                        catch (Exception)
                        {
                            logger.Verbose("Bundles: the previous 'default' bundle can't be read: deleting it");
                            outputDatabase.BundleBackend.DeleteBundles(x => Path.GetFileNameWithoutExtension(x) == "default");
                        }
                        var outputBundleBackend = outputDatabase.BundleBackend;

                        var outputGroupBundleBackends = new Dictionary<string, BundleOdbBackend>();

                        if (rootPackage.OutputGroupDirectories != null)
                        {
                            foreach (var item in rootPackage.OutputGroupDirectories)
                            {
                                var path = Path.Combine(rootPackage.RootDirectory, item.Value);
                                var vfsPath = "/data_group_" + item.Key;
                                var vfsDatabasePath = vfsPath + "/db";

                                // Mount VFS for output database (currently disabled because already done in ProjectBuilder.CopyBuildToOutput)
                                vfsToDisposeList.Add(VirtualFileSystem.MountFileSystem(vfsPath, path));
                                VirtualFileSystem.CreateDirectory(vfsDatabasePath);

                                outputGroupBundleBackends.Add(item.Key, new BundleOdbBackend(vfsDatabasePath));
                            }
                        }

                        // Pass7: Assign bundle backends
                        foreach (var bundle in sortedBundles)
                        {
                            BundleOdbBackend bundleBackend;
                            if (bundle.Source.OutputGroup == null)
                            {
                                // No output group, use OutputDirectory
                                bundleBackend = outputBundleBackend;
                            }
                            else if (!outputGroupBundleBackends.TryGetValue(bundle.Source.OutputGroup, out bundleBackend))
                            {
                                // Output group not found in OutputGroupDirectories, let's issue a warning and fallback to OutputDirectory
                                logger.Warning($"Bundles: could not find OutputGroup {bundle.Source.OutputGroup} for bundle {bundle.Name} in ProjectBuildProfile.OutputGroupDirectories");
                                bundleBackend = outputBundleBackend;
                            }

                            bundle.BundleBackend = bundleBackend;
                        }

                        CleanUnknownBundles(outputBundleBackend, resolvedBundles);

                        foreach (var bundleBackend in outputGroupBundleBackends)
                        {
                            CleanUnknownBundles(bundleBackend.Value, resolvedBundles);
                        }

                        // Pass8: Pack actual data
                        foreach (var bundle in sortedBundles)
                        {
                            // Compute dependencies (by bundle names)
                            var dependencies = bundle.Dependencies.Select(x => x.Name).Distinct().ToList();

                            BundleOdbBackend bundleBackend;
                            if (bundle.Source.OutputGroup == null)
                            {
                                // No output group, use OutputDirectory
                                bundleBackend = outputBundleBackend;
                            }
                            else if (!outputGroupBundleBackends.TryGetValue(bundle.Source.OutputGroup, out bundleBackend))
                            {
                                // Output group not found in OutputGroupDirectories, let's issue a warning and fallback to OutputDirectory
                                logger.Warning($"Bundles: could not find OutputGroup {bundle.Source.OutputGroup} for bundle {bundle.Name} in ProjectBuildProfile.OutputGroupDirectories");
                                bundleBackend = outputBundleBackend;
                            }

                            var topBundleUrl = objDatabase.CreateBundle(bundle.ObjectIds.ToArray(), bundle.Name, bundleBackend, disableCompressionIds, bundle.IndexMap, dependencies, useIncrementalBundles);
                            // Expand list of incremental bundles
                            BundleOdbBackend.ReadBundleHeader(topBundleUrl, out var bundleUrls);
                            var written = false;
                            foreach (var bundleUrl in bundleUrls)
                            {
                                var bundleFile = new FileInfo(VirtualFileSystem.GetAbsolutePath(bundleUrl));
                                bundleFiles.Add(bundleFile.FullName);
                                if (bundleFile.Exists && bundleFile.LastWriteTimeUtc >= writeStart)
                                {
                                    written = true;
                                    writtenBytes += bundleFile.Length;
                                }
                            }
                            if (written)
                                writtenBundles++;
                        }

                        // Dispose VFS created for groups
                        foreach (var vfsToDispose in vfsToDisposeList)
                        {
                            try
                            {
                                vfsToDispose.Dispose();
                            }
                            catch (Exception ex)
                            {
                                logger.Error($"Unable to dispose VFS [{vfsToDispose.RootPath}]", ex);
                            }
                        }
                    }
                }
            }

            var time = BuildDuration.Format(clock.Elapsed);
            logger.Info(writtenBundles == 0 ? $"Bundles: up to date ({time})" : $"Bundles: {writtenBundles} written ({FormatSize(writtenBytes)}, {time})");
        }

        private static string FormatSize(long bytes) => bytes >= 1024 * 1024
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MB")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(bytes / 1024, 1)} KB");

        private static void CleanUnknownBundles(BundleOdbBackend outputBundleBackend, Dictionary<string, ResolvedBundle> resolvedBundles)
        {
            // Delete previous bundles
            outputBundleBackend.DeleteBundles(bundleFile =>
            {
                // Ensure we have proper extension, otherwise delete
                if (Path.GetExtension(bundleFile) != BundleOdbBackend.BundleExtension)
                    return true;

                // Only keep bundles that are supposed to be output with same BundleBackend
                ResolvedBundle bundle;
                var bundleName = Path.GetFileNameWithoutExtension(bundleFile);
                return !resolvedBundles.TryGetValue(Path.GetFileNameWithoutExtension(bundleFile), out bundle)
                        || bundle.BundleBackend != outputBundleBackend;
            });
        }

        private Dictionary<ObjectId, List<string>> referencesByObjectId = new Dictionary<ObjectId, List<string>>();

        /// <summary>
        /// Checks that every reference stored in a chunk is rooted (starts with /Namespace/). If a
        /// reference is bare but its target is indexed under a rooted URL, it was left un-rooted by
        /// mistake (see ReferenceSerializationHelper) and would break bundling and runtime loading.
        /// Reports each one with the asset that holds it, then fails the build.
        /// </summary>
        private void ValidateReferenceRooting(Logger logger, DatabaseFileProvider databaseFileProvider, HashSet<string> assetNamespaces)
        {
            if (assetNamespaces.Count == 0)
                return;

            var contentIndexMap = databaseFileProvider.ContentIndexMap;
            var mismatches = 0;
            foreach (var entry in contentIndexMap.GetMergedIdMap())
            {
                var objectId = entry.Value;
                List<string> references;
                try
                {
                    references = GetChunkReferences(databaseFileProvider, ref objectId);
                }
                catch
                {
                    continue; // not a locally readable chunk (e.g. a dependency object): skip
                }

                foreach (var reference in references)
                {
                    // A reference that is rooted, empty, or already found in the index is fine
                    // (a target in a bare package is meant to stay bare).
                    if (reference.Length == 0 || reference[0] == '/' || contentIndexMap.TryGetValue(reference, out _))
                        continue;

                    // Bare and not found as-is: flag it only if the rooted version is in the index.
                    foreach (var assetNamespace in assetNamespaces)
                    {
                        if (contentIndexMap.TryGetValue("/" + assetNamespace + "/" + reference, out _))
                        {
                            logger.Error($"Content '{entry.Key}' references '{reference}' without its /namespace/ prefix, but that target is indexed as '/{assetNamespace}/{reference}'. The reference was not rooted.");
                            mismatches++;
                            break;
                        }
                    }
                }
            }

            if (mismatches > 0)
                throw new InvalidOperationException($"{mismatches} content reference(s) were not rooted (see errors above); this would break bundling and runtime loading.");
        }

        /// <summary>
        /// Gets and cache the asset url referenced by the chunk with the given identifier.
        /// </summary>
        /// <param name="objectId">The object identifier.</param>
        /// <returns>The list of asset url referenced.</returns>
        private List<string> GetChunkReferences(DatabaseFileProvider databaseFileProvider, ref ObjectId objectId)
        {
            List<string> references;

            // Check the cache
            if (!referencesByObjectId.TryGetValue(objectId, out references))
            {
                // First time, need to scan it
                referencesByObjectId[objectId] = references = new List<string>();

                // Open stream to read list of chunk references
                using (var stream = databaseFileProvider.OpenStream(DatabaseFileProvider.ObjectIdUrl + objectId, VirtualFileMode.Open, VirtualFileAccess.Read))
                {
                    // Read chunk header
                    var streamReader = new BinarySerializationReader(stream);
                    var header = ChunkHeader.Read(streamReader);

                    // Only process chunks
                    if (header != null)
                    {
                        if (header.OffsetToReferences != -1)
                        {
                            // Seek to where references are stored and deserialize them
                            streamReader.UnderlyingStream.Seek(header.OffsetToReferences, SeekOrigin.Begin);

                            List<ChunkReference> chunkReferences = null;
                            streamReader.Serialize(ref chunkReferences, ArchiveMode.Deserialize);

                            foreach (var chunkReference in chunkReferences)
                            {
                                references.Add(chunkReference.Location);
                            }
                        }
                    }
                }
            }

            return references;
        }

        internal void CollectReferences(DatabaseFileProvider databaseFileProvider, Bundle bundle, HashSet<string> assets, string assetUrl, string referencedBy)
        {
            // Already included?
            if (!assets.Add(assetUrl))
                return;

            ObjectId objectId;
            if (!databaseFileProvider.ContentIndexMap.TryGetValue(assetUrl, out objectId))
                throw ContentNotFound(assetUrl, referencedBy, bundle.Name);

            // Include references
            foreach (var reference in GetChunkReferences(databaseFileProvider, ref objectId))
            {
                CollectReferences(databaseFileProvider, bundle, assets, reference, assetUrl);
            }
        }

        internal void CollectBundle(DatabaseFileProvider databaseFileProvider, ResolvedBundle resolvedBundle, string assetUrl, string referencedBy)
        {
            // Check if index map contains it already (that also means object id has been stored as well)
            if (resolvedBundle.DependencyIndexMap.ContainsKey(assetUrl) || resolvedBundle.IndexMap.ContainsKey(assetUrl))
                return;

            ObjectId objectId;
            if (!databaseFileProvider.ContentIndexMap.TryGetValue(assetUrl, out objectId))
                throw ContentNotFound(assetUrl, referencedBy, resolvedBundle.Name);

            // Add asset to index map
            resolvedBundle.IndexMap.Add(assetUrl, objectId);

            // Check if object id has already been added (either as dependency or inside this actual pack)
            // As a consequence, no need to check references since they will somehow be part of this package or one of its dependencies.
            if (resolvedBundle.DependencyObjectIds.Contains(objectId) || !resolvedBundle.ObjectIds.Add(objectId))
                return;

            foreach (var reference in GetChunkReferences(databaseFileProvider, ref objectId))
            {
                CollectBundle(databaseFileProvider, resolvedBundle, reference, assetUrl);
            }
        }

        // Content that compiled content references was not compiled: the build of an asset schedules the assets it
        // references only inside the types its compiler lists in GetRuntimeTypes.
        private static InvalidOperationException ContentNotFound(string assetUrl, string referencedBy, string bundleName)
        {
            if (referencedBy is null)
                return new InvalidOperationException($"Could not find asset {assetUrl} for bundle {bundleName}: no compiled content was found. "
                    + "Include it in the build as a root asset (in Game Studio: \"Include in build as root asset\") or reference it from one, and check for earlier build errors.");

            return new InvalidOperationException($"Could not find content [{assetUrl}], referenced by [{referencedBy}], for bundle {bundleName}: nothing compiled it. "
                + $"The compiler of the asset that makes [{referencedBy}] must list the type that holds the reference in its GetRuntimeTypes, "
                + "so that the build compiles the assets it references.");
        }

        private static string FirstSegment(string rootedPath)
        {
            var end = rootedPath.IndexOf('/', 1);
            return end < 0 ? rootedPath.Substring(1) : rootedPath.Substring(1, end - 1);
        }

        /// <summary>
        /// Performs a topological sort.
        /// </summary>
        /// <typeparam name="T">The type of item.</typeparam>
        /// <param name="source">The source items.</param>
        /// <param name="dependencies">The function that will give dependencies for a given item.</param>
        /// <returns></returns>
        private static List<T> TopologicalSort<T>(IEnumerable<T> source, Func<T, IEnumerable<T>> dependencies)
        {
            var result = new List<T>();
            var temporaryMark = new HashSet<T>();
            var mark = new HashSet<T>();

            foreach (var item in source)
                TopologicalSortVisit(item, temporaryMark, mark, result, dependencies);

            return result;
        }

        private static void TopologicalSortVisit<T>(T item, HashSet<T> temporaryMark, HashSet<T> mark, List<T> result, Func<T, IEnumerable<T>> dependencies)
        {
            // Already processed?
            if (mark.Contains(item))
                return;

            if (temporaryMark.Contains(item))
                throw new InvalidOperationException(string.Format("Cyclic dependency found, involving {0}", item));

            temporaryMark.Add(item);

            foreach (var dep in dependencies(item))
                TopologicalSortVisit(dep, temporaryMark, mark, result, dependencies);

            mark.Add(item);
            result.Add(item);
        }
    }
}
