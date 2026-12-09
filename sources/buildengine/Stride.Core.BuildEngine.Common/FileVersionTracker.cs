// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Stride.Core.Diagnostics;
using Stride.Core.Storage;

namespace Stride.Core.BuildEngine;

/// <summary>
/// A tracker of file date.
/// </summary>
public class FileVersionTracker : IDisposable
{
    private static readonly string DefaultFileVersionTrackerFile = Path.Combine("stride", "FileVersionTracker.cache");
    private static readonly TimeSpan BusyFileTimeout = TimeSpan.FromSeconds(30);
    private readonly FileVersionStorage storage;
    private readonly Dictionary<FileVersionKey, object> locks;
    private static readonly Logger log = GlobalLogger.GetLogger("FileVersionTracker");
    private static readonly object lockDefaultTracker = new();
    private static FileVersionTracker? defaultFileVersionTracker;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileVersionTracker"/> class.
    /// </summary>
    /// <param name="stream">The stream.</param>
    public FileVersionTracker(Stream stream)
    {
        storage = new FileVersionStorage(stream);
        locks = [];
    }

    /// <summary>
    /// Gets the default file version tracker for this machine.
    /// </summary>
    /// <returns>FileVersionTracker.</returns>
    /// <remarks>
    /// The file is <c>stride/FileVersionTracker.cache</c> in the local application data folder, unless the
    /// <c>STRIDE_FILE_VERSION_CACHE</c> environment variable gives the path of another file. Child processes inherit
    /// the variable, so builds in throwaway folders, such as tests, can keep their entries out of the machine's file.
    /// </remarks>
    public static FileVersionTracker GetDefault()
    {
        lock (lockDefaultTracker)
        {
            if (defaultFileVersionTracker == null)
            {
                var filePath = Environment.GetEnvironmentVariable("STRIDE_FILE_VERSION_CACHE") is { Length: > 0 } cachePath
                    ? Path.GetFullPath(cachePath)
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), DefaultFileVersionTrackerFile);
                var directory = Path.GetDirectoryName(filePath);
                if (directory != null && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Loads the file version cache
                defaultFileVersionTracker = Load(filePath);
            }
        }
        return defaultFileVersionTracker;
    }

    /// <summary>
    /// Loads previous versions stored from the specified file path.
    /// </summary>
    /// <param name="filePath">The file path.</param>
    /// <returns>FileVersionTracker.</returns>
    /// <remarks>
    /// When the file stays busy or cannot be opened, the tracker keeps its hashes in memory only.
    /// </remarks>
    public static FileVersionTracker Load(string filePath)
    {
        // Try to compact it before using it
        FileVersionStorage.Compact(filePath);

        bool isFirstPass = true;
        while (true)
        {
            if (OpenShared(filePath) is not { } fileStream)
                return new FileVersionTracker(new MemoryStream());

            var tracker = new FileVersionTracker(fileStream);
            try
            {
                tracker.storage.LoadNewValues();
                return tracker;
            }
            catch (Exception)
            {
                // If an exception occurred, we are going to try to recover from it by reseting it.
                // reset file length to 0
                fileStream.SetLength(0);
                tracker.Dispose();
                if (!isFirstPass)
                {
                    throw;
                }
            }
            isFirstPass = false;
        }
    }

    private static FileStream? OpenShared(string filePath)
    {
        // Another process holds the file alone while it compacts it, which can take seconds on a large file
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(filePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            }
            catch (IOException) when (watch.Elapsed < BusyFileTimeout)
            {
                Thread.Sleep(50 + Random.Shared.Next(100));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Warning($"Cannot open the file version cache [{filePath}]: the hashes of this build are not kept", e);
                return null;
            }
        }
    }

    public ObjectId ComputeFileHash(string filePath)
    {
        var inputVersionKey = new FileVersionKey(filePath);
        storage.LoadNewValues();

        // Perform a lock per file as it can be expensive to compute 
        // them at the same time (for large file)
        object? versionLock;
        lock (locks)
        {
            if (!locks.TryGetValue(inputVersionKey, out versionLock))
            {
                versionLock = new object();
                locks.Add(inputVersionKey, versionLock);
            }
        }

        var hash = ObjectId.Empty;
        lock (versionLock)
        {
            if (!storage.TryGetValue(inputVersionKey, out hash))
            {
                // TODO: we might want to allow retries, timeout, etc. since file processed here are files currently being edited by user
                try
                {
                    using var fileStream = File.OpenRead(filePath);
                    using var stream = new DigestStream(Stream.Null);
                    fileStream.CopyTo(stream);
                    hash = stream.CurrentHash;
                    storage[inputVersionKey] = hash;
                }
                catch (Exception ex)
                {
                    // Not kept: the key may still describe a readable file (locked for now, or deleted then restored with its date)
                    log.Debug($"Cannot calculate hash for file [{filePath}]", ex);
                }
            }
        }

        return hash;
    }

    public void Dispose()
    {
        storage.Dispose();
    }
}

[DataContract]
public struct FileVersionKey : IEquatable<FileVersionKey>
{
    public string Path;

    public DateTime LastModifiedDate;

    public long FileSize;

    public FileVersionKey(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Path = path;
        LastModifiedDate = DateTime.MinValue;
        FileSize = -1;

        // FileInfo reads the date and the size once, when Exists is read: a file deleted afterwards does not make Length throw
        var fileInfo = new FileInfo(path);
        if (fileInfo.Exists)
        {
            LastModifiedDate = fileInfo.LastWriteTime;
            FileSize = fileInfo.Length;
        }
    }

    public readonly bool Equals(FileVersionKey other)
    {
        return string.Equals(Path, other.Path) && LastModifiedDate.Equals(other.LastModifiedDate) && FileSize == other.FileSize;
    }

    public override readonly bool Equals(object? obj)
    {
        if (ReferenceEquals(null, obj)) return false;
        return obj is FileVersionKey key && Equals(key);
    }

    public override readonly int GetHashCode()
    {
        return HashCode.Combine(Path, LastModifiedDate, FileSize);
    }

    public static bool operator ==(FileVersionKey left, FileVersionKey right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(FileVersionKey left, FileVersionKey right)
    {
        return !left.Equals(right);
    }
}
