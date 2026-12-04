// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.IO;

namespace Stride.Core.Windows;

/// <summary>
/// A class representing an thread-safe, process-safe file lock.
/// </summary>
public sealed class FileLock : IDisposable
{
    private FileStream lockFile;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileLock"/> class.
    /// </summary>
    /// <param name="lockFile">A file that was locked.</param>
    private FileLock(FileStream lockFile)
    {
        this.lockFile = lockFile;
    }

    /// <summary>
    /// Releases the file lock.
    /// </summary>
    public void Dispose()
    {
        if (lockFile != null)
        {
            if (OperatingSystem.IsWindows())
            {
                NativeLockFile.TryUnlockFile(lockFile, 0, uint.MaxValue);
                lockFile.Dispose();

                // Try to delete the file: it fails while another FileLock has it open. Not on Unix, where it would succeed,
                // and a third process could then lock a new file while a second one holds the old one.
                // Ideally we would use FileOptions.DeleteOnClose, but it doesn't seem to work well with FileShare for second instance
                try
                {
                    File.Delete(lockFile.Name);
                }
                catch (Exception)
                {
                }
            }
            else
            {
                lockFile.Dispose();
            }

            lockFile = null;
        }
    }

    /// <summary>
    /// Tries to take ownership of the file lock without waiting.
    /// </summary>
    /// Tries to take ownership of the file lock within a given delay.
    /// <returns>A new instance of <see cref="FileLock"/> if the ownership could be taken, <c>null</c> otherwise.</returns>
    /// <remarks>The returned <see cref="FileLock"/> must be disposed to release the mutex.</remarks>
    public static FileLock? TryLock(string name)
    {
        return Wait(name, 0);
    }

    /// <summary>
    /// Waits indefinitely to take ownership of the file lock.
    /// </summary>
    /// Tries to take ownership of the file lock within a given delay.
    /// <returns>A new instance of <see cref="FileLock"/> if the ownership could be taken, <c>null</c> otherwise.</returns>
    /// <remarks>The returned <see cref="FileLock"/> must be disposed to release the file lock.</remarks>
    public static FileLock? Wait(string name)
    {
        return Wait(name, -1);
    }

    /// <summary>
    /// Tries to take ownership of the file lock within a given delay.
    /// </summary>
    /// <param name="name">A unique name identifying the file lock.</param>
    /// <param name="millisecondsTimeout">The maximum delay to wait before returning, in milliseconds.</param>
    /// <returns>A new instance of <see cref="FileLock"/> if the ownership could be taken, <c>null</c> otherwise.</returns>
    /// <remarks>
    /// The returned <see cref="FileLock"/> must be disposed to release the file lock.
    /// Calling this method with 0 for <see paramref="millisecondsTimeout"/> is equivalent to call <see cref="TryLock"/>.
    /// Calling this method with a negative value for <see paramref="millisecondsTimeout"/> is equivalent to call <see cref="Wait(string)"/>.
    /// </remarks>
    public static FileLock? Wait(string name, int millisecondsTimeout)
    {
        if (millisecondsTimeout != 0 && millisecondsTimeout != -1)
            throw new NotImplementedException("GlobalMutex.Wait() is implemented only for millisecondsTimeout 0 or -1");

        var wait = millisecondsTimeout == -1;
        if (!OperatingSystem.IsWindows())
            return LockUnix(name, wait);

        // We open with FileShare.ReadWrite mode so that a second FileLock can open the file and wait in LockFileEx.
        var fileLock = new FileStream(name, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        if (NativeLockFile.TryLockFile(fileLock, 0, uint.MaxValue, exclusive: true, failImmediately: !wait))
            return new FileLock(fileLock);

        fileLock.Dispose();
        return null;
    }

    // On Unix, .NET puts a flock on each FileStream it opens, until the stream is closed: an exclusive one with FileShare.None.
    // That flock is the lock. The open fails with EWOULDBLOCK while another FileLock holds it, in this process too,
    // so waiting is a retry that never blocks in the kernel. There is no lock when DOTNET_SYSTEM_IO_DISABLEFILELOCKING is set.
    private static FileLock? LockUnix(string name, bool wait)
    {
        while (true)
        {
            try
            {
                return new FileLock(new FileStream(name, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None));
            }
            catch (IOException e) when (e.HResult == EWOULDBLOCK)
            {
                if (!wait)
                    return null;
                Thread.Sleep(100);
            }
        }
    }

    // The errno that .NET gives as HResult when another stream holds the flock of the file.
    private static readonly int EWOULDBLOCK = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 11 : 35;
}
