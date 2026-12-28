// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.IO;

/// <summary>
/// A file system implementation for IVirtualFileProvider.
/// </summary>
public partial class FileSystemProvider : VirtualFileProviderBase
{
    public static readonly char VolumeSeparatorChar = Path.VolumeSeparatorChar;
    public static readonly char DirectorySeparatorChar = Path.DirectorySeparatorChar;
    public static readonly char AltDirectorySeparatorChar = AltDirectorySeparatorChar == '/' ? '\\' : '/';

    /// <summary>
    /// Base path of this provider (every path will be relative to this one).
    /// </summary>
    private string? localBasePath;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemProvider" /> class with the given base path.
    /// </summary>
    /// <param name="rootPath">The root path of this provider.</param>
    /// <param name="localBasePath">The path to a local directory where this instance will load the files from.</param>
    public FileSystemProvider(string rootPath, string? localBasePath) : base(rootPath)
    {
        ChangeBasePath(localBasePath);
    }

    public void ChangeBasePath(string? basePath)
    {
        // Empty resolves to OS filesystem root, relative resolves to CWD — both surprising.
        // null stays allowed (constructor passthrough mode).
        if (basePath is not null)
        {
            if (string.IsNullOrWhiteSpace(basePath))
                throw new ArgumentException("Base path must be non-empty (use null for passthrough).", nameof(basePath));
            if (!Path.IsPathRooted(basePath))
                throw new ArgumentException($"Base path must be absolute, got '{basePath}'.", nameof(basePath));
        }

        localBasePath = basePath?.Replace(AltDirectorySeparatorChar, DirectorySeparatorChar);

        // Ensure localBasePath ends with a \
        if (localBasePath?.EndsWith(DirectorySeparatorChar) == false)
            localBasePath += DirectorySeparatorChar;
    }

    protected virtual string ConvertUrlToFullPath(string url)
    {
        if (localBasePath == null)
            return url;
        return localBasePath + url.Replace(VirtualFileSystem.DirectorySeparatorChar, DirectorySeparatorChar);
    }

    protected virtual string ConvertFullPathToUrl(string path)
    {
        if (localBasePath == null)
            return path;

        if (!path.StartsWith(localBasePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Trying to convert back a path that is not in this file system provider.");

        return path[localBasePath.Length..].Replace(DirectorySeparatorChar, VirtualFileSystem.DirectorySeparatorChar);
    }

    public override bool DirectoryExists(string url)
    {
        var path = ConvertUrlToFullPath(url);
        return Directory.Exists(path);
    }

    /// <inheritdoc/>
    public override void CreateDirectory(string url)
    {
        var path = ConvertUrlToFullPath(url);
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Unable to create directory [{0}]".ToFormat(path), ex);
        }
    }

    /// <inheritdoc/>
    public override bool FileExists(string url)
    {
        return File.Exists(ConvertUrlToFullPath(url));
    }

    public override long FileSize(string url)
    {
        var fileInfo = new FileInfo(ConvertUrlToFullPath(url));
        return fileInfo.Length;
    }

    /// <inheritdoc/>
    public override void FileDelete(string url)
    {
        File.Delete(ConvertUrlToFullPath(url));
    }

    /// <inheritdoc/>
    public override void FileMove(string sourceUrl, string destinationUrl)
    {
        File.Move(ConvertUrlToFullPath(sourceUrl), ConvertUrlToFullPath(destinationUrl));
    }

    /// <inheritdoc/>
    public override void FileMove(string sourceUrl, string destinationUrl, bool overwrite)
    {
        // A rename over the destination: atomic on the same volume
        File.Move(ConvertUrlToFullPath(sourceUrl), ConvertUrlToFullPath(destinationUrl), overwrite);
    }

    /// <inheritdoc/>
    public override void FileMove(string sourceUrl, IVirtualFileProvider destinationProvider, string destinationUrl)
    {
        if (destinationProvider is FileSystemProvider fsProvider)
        {
            destinationProvider.CreateDirectory(destinationUrl[..destinationUrl.LastIndexOf(VirtualFileSystem.DirectorySeparatorChar)]);
            File.Move(ConvertUrlToFullPath(sourceUrl), fsProvider.ConvertUrlToFullPath(destinationUrl));
        }
        else
        {
            using (Stream sourceStream = OpenStream(sourceUrl, VirtualFileMode.Open, VirtualFileAccess.Read),
                   destinationStream = destinationProvider.OpenStream(destinationUrl, VirtualFileMode.CreateNew, VirtualFileAccess.Write))
            {
                sourceStream.CopyTo(destinationStream);
            }
            File.Delete(ConvertUrlToFullPath(sourceUrl));
        }
    }

    public override string GetAbsolutePath(string path)
    {
        return ConvertUrlToFullPath(path);
    }

    /// <inheritdoc/>
    public override bool TryGetFileLocation(string path, out string filePath, out long start, out long end)
    {
        filePath = ConvertUrlToFullPath(path);
        start = 0;
        end = -1;
        return true;
    }

    /// <inheritdoc/>
    public override string[] ListFiles(string url, string searchPattern, VirtualSearchOption searchOption)
    {
        return Directory.GetFiles(ConvertUrlToFullPath(url), searchPattern, (SearchOption)searchOption).Select(ConvertFullPathToUrl).ToArray();
    }

#if STRIDE_PLATFORM_IOS
    public bool AutoSetSkipBackupAttribute { get; set; }

    private const int LOCK_UN = 8;

    [System.Runtime.InteropServices.DllImport("/usr/lib/libSystem.dylib")]
    private static extern int flock(int fd, int operation);
#endif

    /// <inheritdoc/>
    public override Stream OpenStream(string url, VirtualFileMode mode, VirtualFileAccess access, VirtualFileShare share = VirtualFileShare.Read, StreamFlags streamType = StreamFlags.None)
    {
        if (localBasePath != null && url.Split(VirtualFileSystem.DirectorySeparatorChar, VirtualFileSystem.AltDirectorySeparatorChar).Contains(".."))
            throw new InvalidOperationException("Relative path is not allowed in FileSystemProvider.");
        var filename = ConvertUrlToFullPath(url);
        var result = new FileStream(filename, (FileMode)mode, (FileAccess)access, (FileShare)share);

#if STRIDE_PLATFORM_IOS
        // .NET 10 locks every file it opens, and iOS kills a suspended app that holds a lock outside its data folder (0xdead10cc),
        // such as on a file of the app bundle. .NET 11 doesn't lock on iOS. Exclusive opens keep their lock.
        if (Environment.Version.Major < 11 && share != VirtualFileShare.None)
            flock((int)result.SafeFileHandle.DangerousGetHandle(), LOCK_UN);

        if (AutoSetSkipBackupAttribute && (mode == VirtualFileMode.CreateNew || mode == VirtualFileMode.Create || mode == VirtualFileMode.OpenOrCreate))
        {
            Foundation.NSFileManager.SetSkipBackupAttribute(filename, true);
        }
#endif

        return result;
    }

    public override DateTime GetLastWriteTime(string url)
    {
        return File.GetLastWriteTime(ConvertUrlToFullPath(url));
    }
}
