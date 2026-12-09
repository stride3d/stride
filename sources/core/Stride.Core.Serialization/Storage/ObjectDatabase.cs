// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Stride.Core.IO;
using Stride.Core.Serialization.Contents;

namespace Stride.Core.Storage;

/// <summary>
/// Gives access to the object database.
/// </summary>
public class ObjectDatabase : IDisposable
{
    // Loaded Hash => Blob mapping
    private static readonly Dictionary<ObjectId, Blob> LoadedBlobs = [];

    // When reading, first try backendRead2, then backendRead1.
    // When writing, try backendWrite.
    private readonly IOdbBackend backendRead1;
    private readonly IOdbBackend backendRead2;
    private readonly IOdbBackend backendWrite;

    // Object ids touched (build-cache hits) this session. Re-touched periodically via
    // RetouchWorkingSet so the open working set stays warm for mtime-LRU GC even during long idle
    // stretches with no rebuilds. The editor never populates ContentIndexMap, so this is the only
    // reliable live set. Session-scoped: reset when the database is recreated on the next open.
    private readonly ConcurrentDictionary<ObjectId, byte> touchedObjectIds = new();

    // The folder of the shared index files: the writable store when there is one
    private readonly string sharedIndexUrl;
    private readonly Dictionary<string, ContentIndexMap> sharedIndexes = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="ObjectDatabase" /> class.
    /// </summary>
    /// <param name="vfsMainUrl">The VFS main URL.</param>
    /// <param name="indexName">Name of the index file.</param>
    /// <param name="vfsAdditionalUrl">The VFS additional URL. It will be used only if vfsMainUrl is read-only.</param>
    /// <param name="loadDefaultBundle"></param>
    /// <param name="defaultBundleName">Bundle name to load when <paramref name="loadDefaultBundle"/> is true.</param>
    public ObjectDatabase(string vfsMainUrl, string indexName, string? vfsAdditionalUrl = null, bool loadDefaultBundle = true, string defaultBundleName = "default")
    {
        ArgumentNullException.ThrowIfNull(vfsMainUrl);

        // Create the merged asset index map
        ContentIndexMap = new ObjectDatabaseContentIndexMap();

        // Try to open file backends
        bool isDesktop = Platform.Type is PlatformType.Windows or PlatformType.Linux or PlatformType.macOS;
        var backend = new FileOdbBackend(vfsMainUrl, indexName, !isDesktop);

        ContentIndexMap.Merge(backend.ContentIndexMap);
        if (backend.IsReadOnly)
        {
            backendRead1 = backend;
            if (vfsAdditionalUrl != null)
            {
                backendWrite = backendRead2 = new FileOdbBackend(vfsAdditionalUrl, indexName, false);
                ContentIndexMap.Merge(backendWrite.ContentIndexMap);
            }
        }
        else
        {
            backendWrite = backendRead1 = backend;
        }

        ContentIndexMap.WriteableContentIndexMap = backendWrite.ContentIndexMap;
        sharedIndexUrl = backend.IsReadOnly && vfsAdditionalUrl != null ? vfsAdditionalUrl : vfsMainUrl;

        BundleBackend = new BundleOdbBackend(vfsMainUrl);

        ContentAliases = LoadContentAliases(vfsMainUrl, defaultBundleName);

        // Try to open the default pack file synchronously
        if (loadDefaultBundle)
        {
            try
            {
                BundleBackend.LoadBundle(defaultBundleName, ContentIndexMap).GetAwaiter().GetResult();
            }
            catch (FileNotFoundException)
            {
            }
        }
    }

    public ObjectDatabaseContentIndexMap ContentIndexMap { get; }

    public BundleOdbBackend BundleBackend { get; }

    /// <summary>
    /// Bare-to-rooted URL aliases (using semantics for namespaced packages); empty when none shipped.
    /// One "bare|rooted" entry per line ('|' cannot appear in URLs).
    /// </summary>
    public IReadOnlyDictionary<string, string> ContentAliases { get; }

    // Bundle-specific aliases first (a combined host packages one "<bundle>.aliases" per suite so each
    // suite's bare names stay in scope); fall back to the shared "aliases" (the standalone single-package case).
    private static Dictionary<string, string> LoadContentAliases(string vfsMainUrl, string bundleName)
    {
        var bundleAliasesUrl = $"{vfsMainUrl}/{bundleName}.aliases";
        return LoadContentAliases(VirtualFileSystem.FileExists(bundleAliasesUrl) ? bundleAliasesUrl : vfsMainUrl + "/aliases");
    }

    private static Dictionary<string, string> LoadContentAliases(string aliasesUrl)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!VirtualFileSystem.FileExists(aliasesUrl))
            return aliases;

        using var stream = VirtualFileSystem.OpenStream(aliasesUrl, VirtualFileMode.Open, VirtualFileAccess.Read);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var separator = line.IndexOf('|');
            if (separator > 0)
                aliases[line[..separator]] = line[(separator + 1)..];
        }
        return aliases;
    }

    /// <summary>
    /// Creates a new instance of the <see cref="ObjectDatabase"/> class using default database path, index name, and local database path, and loading default bundle.
    /// </summary>
    /// <param name="defaultBundleName">Name of the bundle to load (defaults to <c>"default"</c>).</param>
    /// <returns>A new instance of the <see cref="ObjectDatabase"/> class.</returns>
    public static ObjectDatabase CreateDefaultDatabase(string defaultBundleName = "default")
    {
        return new ObjectDatabase(VirtualFileSystem.ApplicationDatabasePath, VirtualFileSystem.ApplicationDatabaseIndexName, VirtualFileSystem.LocalDatabasePath, loadDefaultBundle: true, defaultBundleName);
    }

    /// <summary>
    /// Gets the index file <c>index.&lt;name&gt;</c> of this database, which every process that uses the database shares.
    /// </summary>
    /// <param name="name">The name of the index.</param>
    /// <param name="create"><c>true</c> to create the file when it doesn't exist; otherwise the method gives <c>null</c>.</param>
    /// <remarks>
    /// Its entries can be written again, and the last value of a URL wins. Call <see cref="Store{T}.LoadNewValues"/>
    /// before a lookup to see what other processes wrote.
    /// </remarks>
    public ContentIndexMap? GetSharedIndex(string name, bool create)
    {
        lock (sharedIndexes)
        {
            if (sharedIndexes.TryGetValue(name, out var index))
                return index;

            var url = $"{sharedIndexUrl}/index.{name}";
            if (!create && !VirtualFileSystem.FileExists(url))
                return null;

            index = Serialization.Contents.ContentIndexMap.Load(url, isReadOnly: backendWrite == null);
            sharedIndexes.Add(name, index);
            return index;
        }
    }

    public void Dispose()
    {
        lock (sharedIndexes)
        {
            foreach (var index in sharedIndexes.Values)
                index.Dispose();
            sharedIndexes.Clear();
        }

        backendRead1.Dispose();
        if (backendRead2 != null && !ReferenceEquals(backendRead2, backendRead1))
        {
            backendRead2.Dispose();
        }
        if (backendWrite != null && !ReferenceEquals(backendRead2, backendWrite) && !ReferenceEquals(backendRead2, backendRead1))
        {
            backendWrite.Dispose();
        }
    }

    public string? CreateBundle(ObjectId[] objectIds, string bundleName, BundleOdbBackend bundleBackend, ISet<ObjectId> disableCompressionIds, Dictionary<string, ObjectId> indexMap, IList<string> dependencies, bool useIncrementalBundle)
    {
        if (bundleBackend == null)
            throw new InvalidOperationException("Can't pack files.");

        if (objectIds.Length == 0)
            return null;

        var packUrl = bundleBackend.BundleDirectory + bundleName + BundleOdbBackend.BundleExtension; // we don't want the pack to be compressed in the APK on android

        // Create pack
        BundleOdbBackend.CreateBundle(packUrl, backendRead1, objectIds, disableCompressionIds, indexMap, dependencies, useIncrementalBundle);
        return packUrl;
    }

    public bool TryGetObjectLocation(ObjectId objectId, [NotNullWhen(true)] out string? filePath, out long start, out long end)
    {
        if (BundleBackend != null && BundleBackend.TryGetObjectLocation(objectId, out filePath, out start, out end))
            return true;

        foreach (var backend in new[] { backendRead1, backendRead2 })
        {
            if (backend?.Exists(objectId) == true)
            {
                filePath = backend.GetFilePath(objectId);
                start = 0;
                end = backend.GetSize(objectId);
                return true;
            }
        }

        filePath = null;
        start = 0;
        end = 0;
        return false;
    }

    /// <summary>
    /// Loads the specified bundle.
    /// </summary>
    /// <param name="bundleName">Name of the bundle.</param>
    /// <returns>Task that will complete when bundle is loaded.</returns>
    public Task LoadBundle(string bundleName)
    {
        return BundleBackend.LoadBundle(bundleName, ContentIndexMap);
    }

    /// <summary>
    /// Unloads the specified bundle.
    /// </summary>
    /// <param name="bundleName">Name of the bundle.</param>
    public void UnloadBundle(string bundleName)
    {
        BundleBackend.UnloadBundle(bundleName, ContentIndexMap);
    }

    public IEnumerable<ObjectId> EnumerateObjects()
    {
        var result = backendRead1.EnumerateObjects();

        if (BundleBackend != null)
            result = result.Union(BundleBackend.EnumerateObjects());

        if (backendRead2 != null)
            result = result.Union(backendRead2.EnumerateObjects());

        return result;
    }

    public IEnumerable<ObjectId> EnumerateLooseObjects()
    {
        return backendRead1.EnumerateObjects();
    }

    public void Delete(ObjectId objectId)
    {
        if (backendWrite == null)
            throw new InvalidOperationException("Read-only object database.");

        backendWrite.Delete(objectId);
    }

    /// <summary>
    /// Refreshes an object's last-use time for mtime-LRU GC and records it in the session working set
    /// (see <see cref="RetouchWorkingSet"/>). Best-effort and throttled; only the writable loose-file
    /// store supports it (bundles/read-only backends are skipped).
    /// </summary>
    public void Touch(ObjectId objectId)
    {
        touchedObjectIds.TryAdd(objectId, 0);
        (backendWrite as FileOdbBackend)?.Touch(objectId);
    }

    /// <summary>
    /// Re-touches every object hit this session so the working set doesn't age out of the mtime-LRU
    /// cache while the editor sits idle (no rebuilds to touch it on-hit). Throttled per file.
    /// </summary>
    public void RetouchWorkingSet()
    {
        if (backendWrite is not FileOdbBackend backend)
            return;

        foreach (var entry in touchedObjectIds)
            backend.Touch(entry.Key);
    }

    public bool Exists(ObjectId objectId)
    {
        return (BundleBackend?.Exists(objectId) == true) || backendRead1.Exists(objectId) || (backendRead2?.Exists(objectId) == true);
    }

    public int GetSize(ObjectId objectId)
    {
        if (BundleBackend?.Exists(objectId) == true)
            return BundleBackend.GetSize(objectId);

        if (backendRead1.Exists(objectId))
            return backendRead1.GetSize(objectId);

        if (backendRead2 == null)
            throw new FileNotFoundException();

        return backendRead2.GetSize(objectId);
    }

    public string GetFilePath(ObjectId objectId)
    {
        if (BundleBackend?.Exists(objectId) == true)
            throw new InvalidOperationException();

        if (backendRead1.Exists(objectId))
            return backendRead1.GetFilePath(objectId);

        if (backendRead2?.Exists(objectId) == true)
            return backendRead2.GetFilePath(objectId);

        return backendWrite.GetFilePath(objectId);
    }

    /// <summary>
    /// Writes the specified data using the active <see cref="IOdbBackend"/>.
    /// </summary>
    /// <param name="data">The data.</param>
    /// <param name="size">The size.</param>
    /// <param name="forceWrite">Set to true to force writing the datastream even if a content is already stored with the same id. Default is false.</param>
    /// <returns>The <see cref="ObjectId"/> of the given data.</returns>
    public unsafe ObjectId Write(IntPtr data, int size, bool forceWrite = false)
    {
        if (backendWrite == null)
            throw new InvalidOperationException("Read-only object database.");

        var ums = new UnmanagedMemoryStream((byte*)data, size, capacity: size, access: FileAccess.Write);
        return backendWrite.Write(ObjectId.Empty, ums, size, forceWrite);
    }

    /// <summary>
    /// Writes the specified data using the active <see cref="IOdbBackend"/>.
    /// </summary>
    /// <param name="stream">The data stream.</param>
    /// <returns>The <see cref="ObjectId"/> of the given data.</returns>
    public ObjectId Write(Stream stream)
    {
        if (backendWrite == null)
            throw new InvalidOperationException("Read-only object database.");

        return backendWrite.Write(ObjectId.Empty, stream, (int)stream.Length);
    }

    /// <summary>
    /// Writes the specified data using the active <see cref="IOdbBackend"/> and a precomputer <see cref="ObjectId"/>.
    /// </summary>
    /// <param name="stream">The data stream.</param>
    /// <param name="objectId">The precomputed objectId.</param>
    /// <param name="forceWrite">Set to true to force writing the datastream even if a content is already stored with the same id. Default is false.</param>
    /// <returns>The <see cref="ObjectId"/> of the given data, which is the same that the passed one.</returns>
    public ObjectId Write(Stream stream, ObjectId objectId, bool forceWrite = false)
    {
        if (backendWrite == null)
            throw new InvalidOperationException("Read-only object database.");

        return backendWrite.Write(objectId, stream, (int)stream.Length, forceWrite);
    }

    /// <summary>
    /// Opens a stream for the specified <see cref="ObjectId"/>.
    /// </summary>
    /// <param name="objectId">The object identifier.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="access">The access.</param>
    /// <param name="share">The share.</param>
    /// <returns>A Stream.</returns>
    /// <exception cref="System.InvalidOperationException">Read-only object database.</exception>
    public Stream OpenStream(ObjectId objectId, VirtualFileMode mode = VirtualFileMode.Open, VirtualFileAccess access = VirtualFileAccess.Read, VirtualFileShare share = VirtualFileShare.Read)
    {
        if (access == VirtualFileAccess.Read)
        {
            return OpenStreamForRead(objectId, mode, access, share);
        }

        if (backendWrite == null)
            throw new InvalidOperationException("Read-only object database.");

        if (backendRead1 == backendWrite)
        {
            return backendWrite.OpenStream(objectId, mode, access, share);
        }
        else
        {
            using var streamRead = OpenStreamForRead(objectId, VirtualFileMode.Open, VirtualFileAccess.ReadWrite, VirtualFileShare.ReadWrite);
            var stream = backendWrite.OpenStream(objectId, mode, access, share);

            streamRead?.CopyTo(stream);
            stream.Position = 0;
            return stream;
        }
    }

    /// <summary>
    /// Returns a data stream of the data specified <see cref="ObjectId"/>.
    /// </summary>
    /// <param name="objectId">The <see cref="ObjectId"/>.</param>
    /// <param name="checkCache">if set to <c>true</c> [check cache for existing blobs].</param>
    /// <returns>A <see cref="Stream"/> of the requested data.</returns>
    public Stream Read(ObjectId objectId, bool checkCache = false)
    {
        if (checkCache)
        {
            lock (LoadedBlobs)
            {
                // Check if there is already an in-memory blob that we can use.
                if (LoadedBlobs.TryGetValue(objectId, out var blob))
                {
                    return new BlobStream(blob);
                }
            }
        }

        return OpenStream(objectId);
    }

    /// <summary>
    /// Creates a stream that can then be saved directly in the database using <see cref="Write(Stream)"/>.
    /// </summary>
    /// <returns>a stream writer that should be passed to <see cref="Write(Stream)"/> in order to be stored in the database</returns>
    public OdbStreamWriter CreateStream()
    {
        return backendWrite.CreateStream();
    }

    /// <summary>
    /// Creates a in-memory binary blob as a <see cref="Blob"/> that will also be stored using the active <see cref="IOdbBackend"/>.
    /// Even if <see cref="Blob"/> is new (not in the ODB), memory will be copied.
    /// </summary>
    /// <param name="data">The data.</param>
    /// <param name="size">The size.</param>
    /// <returns>The <see cref="Blob"/> containing given data, with its reference count incremented.</returns>
    public unsafe Blob CreateBlob(IntPtr data, int size)
    {
        // Generate hash
        ObjectId objectId;
        var nativeMemoryStream = new UnmanagedMemoryStream((byte*)data, size, capacity: size, access: FileAccess.Write);

        using (var digestStream = new DigestStream(Stream.Null))
        {
            nativeMemoryStream.CopyTo(digestStream);
            objectId = digestStream.CurrentHash;
        }

        lock (LoadedBlobs)
        {
            var blob = Lookup(objectId);

            // Blob doesn't exist yet, so let's create it and save it to ODB.
            if (blob == null)
            {
                // Let's go back to beginning of stream after previous hash
                nativeMemoryStream.Position = 0;

                // Create blob
                blob = new Blob(this, objectId, data, size);
                blob.AddReference();

                // Write to disk
                backendWrite.Write(objectId, nativeMemoryStream, size, false);

                // Add blob to cache
                LoadedBlobs.Add(objectId, blob);
            }

            return blob;
        }
    }

    /// <summary>
    /// Lookups the <see cref="Blob"/> with the specified <see cref="ObjectId"/>.
    /// Any object returned will have its reference count incremented.
    /// </summary>
    /// <param name="objectId">The object id.</param>
    /// <returns>The <see cref="Blob"/> matching this <see cref="ObjectId"/> with an incremented reference count if it exists; [null] otherwise.</returns>
    public Blob? Lookup(ObjectId objectId)
    {
        Blob? blob;
        lock (LoadedBlobs)
        {
            if (!LoadedBlobs.TryGetValue(objectId, out blob))
            {
                if (!Exists(objectId))
                    return null;

                // Load blob if not cached
                var stream = OpenStream(objectId);

                // Create blob and add to cache
                blob = new Blob(this, objectId, stream);
                LoadedBlobs.Add(objectId, blob);

                // Dispose the previously opened stream.
                stream.Dispose();
            }

            // Lookup adds a reference
            blob.AddReference();
        }

        return blob;
    }

    internal static void DestroyBlob(Blob blob)
    {
        // Remove blob from cache when destroyed
        lock (LoadedBlobs)
        {
            if (!LoadedBlobs.Remove(blob.ObjectId))
                throw new InvalidOperationException("Destroying a blob not created through ObjectDatabase.CreateBlob.");
        }
    }

    private Stream OpenStreamForRead(ObjectId objectId, VirtualFileMode mode, VirtualFileAccess access, VirtualFileShare share)
    {
        if (BundleBackend?.Exists(objectId) == true)
            return BundleBackend.OpenStream(objectId, mode, access, share);

        if (backendRead1.Exists(objectId))
            return backendRead1.OpenStream(objectId, mode, access, share);

        if (backendRead2?.Exists(objectId) == true)
            return backendRead2.OpenStream(objectId, mode, access, share);

        throw new FileNotFoundException();
    }
}
