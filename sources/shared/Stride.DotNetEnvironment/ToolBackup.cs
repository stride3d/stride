// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.IO;

namespace Stride.DotNetEnvironment;

/// <summary>
/// An installed global tool moved out of the way, so that <c>dotnet tool update</c> installs it again from scratch: to the
/// installed version, it would say that the tool is already installed and change nothing. An uninstall first would leave no
/// tool when the install then fails; <see cref="Restore"/> puts this one back instead.
/// </summary>
internal sealed class ToolBackup
{
    readonly string storeDirectory;
    readonly string shimPath;
    readonly string directory;

    ToolBackup(string storeDirectory, string shimPath, string directory)
    {
        this.storeDirectory = storeDirectory;
        this.shimPath = shimPath;
        this.directory = directory;
    }

    string StoreCopy => Path.Combine(directory, "store");

    string ShimCopy => Path.Combine(directory, "command");

    /// <summary>The folder of the backup: outside <c>.store</c>, where <c>dotnet tool</c> would take it for a package.</summary>
    public static string BackupDirectory(string toolsDirectory) => Path.Combine(toolsDirectory, ".stride-backup");

    /// <summary>
    /// Moves the versions of <paramref name="packageId"/> in the store and its command <paramref name="shimPath"/> aside,
    /// in place of an older backup. Throws <see cref="IOException"/> or <see cref="System.UnauthorizedAccessException"/>,
    /// with nothing moved, when a file is in use.
    /// </summary>
    public static ToolBackup MoveAside(string toolsDirectory, string packageId, string shimPath)
    {
        var directory = BackupDirectory(toolsDirectory);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
        var backup = new ToolBackup(Path.Combine(toolsDirectory, ".store", packageId.ToLowerInvariant()), shimPath, directory);
        Directory.Move(backup.storeDirectory, backup.StoreCopy);
        try
        {
            File.Move(shimPath, backup.ShimCopy);
        }
        catch
        {
            Directory.Move(backup.StoreCopy, backup.storeDirectory);
            throw;
        }
        return backup;
    }

    /// <summary>Puts the tool back, in place of what a failed install left.</summary>
    public void Restore()
    {
        if (Directory.Exists(storeDirectory))
            Directory.Delete(storeDirectory, recursive: true);
        File.Delete(shimPath);
        Directory.Move(StoreCopy, storeDirectory);
        File.Move(ShimCopy, shimPath);
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>Deletes the backup, once the new install is in place.</summary>
    public void Discard() => Directory.Delete(directory, recursive: true);
}
