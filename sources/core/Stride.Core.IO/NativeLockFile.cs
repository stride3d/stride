// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#pragma warning disable SA1310 // Field names must not contain underscore
using System.Runtime.InteropServices;

namespace Stride.Core.IO;

public static partial class NativeLockFile
{
    // Windows
    [DllImport("Kernel32.dll", SetLastError = true)]
    private static extern bool LockFileEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint flags, uint reserved, uint countLow, uint countHigh, ref NativeOverlapped overlapped);

    [DllImport("Kernel32.dll", SetLastError = true)]
    private static extern bool UnlockFileEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint reserved, uint countLow, uint countHigh, ref NativeOverlapped overlapped);

    internal const uint LOCKFILE_FAIL_IMMEDIATELY = 0x00000001;
    internal const uint LOCKFILE_EXCLUSIVE_LOCK = 0x00000002;

    // Linux, Android
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int fcntl(int fd, int cmd, ref Flock lockInfo);

    // Standard fcntl lock commands (per-process, Linux values)
    private const int F_SETLK = 6;   // Non-blocking

    // OFD lock commands (per-file-description, Linux 3.15+ / Android 5.0+)
    // These behave like Windows LockFileEx — per-handle, not per-process.
    private const int F_OFD_SETLK = 37;   // Non-blocking

    private const short F_RDLCK = 0;
    private const short F_WRLCK = 1;
    private const short F_UNLCK = 2;

    private const int EINVAL = 22;
    // Contention errnos (Linux/Android EAGAIN/EACCES, Windows ERROR_LOCK_VIOLATION) — distinct from EINVAL (unsupported).
    private const int EAGAIN = 11;
    private const int EACCES = 13;
    private const int ERROR_LOCK_VIOLATION = 33;

    [StructLayout(LayoutKind.Sequential)]
    private struct Flock
    {
        public short l_type;
        public short l_whence;  // SEEK_SET = 0
        public long l_start;
        public long l_len;      // 0 = to EOF
        public int l_pid;       // must be 0 for OFD locks
    }

    /// <summary>Outcome of <see cref="TryAcquireFile"/> — contention means retry, unsupported means stop trying.</summary>
    public enum FileLockResult
    {
        Acquired,
        Contended,
        Unsupported,
    }

    /// <summary>
    ///   On Linux/Android: true = use OFD locks, false = use standard fcntl, null = not yet determined.
    /// </summary>
    private static bool? useOfdLocks;

    /// <summary>
    ///   Attempts to lock a byte range of a file.
    /// </summary>
    /// <returns><c>true</c> if the lock was acquired, <c>false</c> if the lock could not be acquired.</returns>
    public static bool TryLockFile(FileStream fileStream, long offset, long count, bool exclusive, bool failImmediately = false)
    {
        if (Platform.Type == PlatformType.Android)
        {
            count = (count + offset > int.MaxValue) ? int.MaxValue - offset : count;
        }

        if (OperatingSystem.IsWindows())
        {
            var countLow = (uint)count;
            var countHigh = (uint)(count >> 32);

            var overlapped = new NativeOverlapped()
            {
                OffsetLow = (int)(offset & uint.MaxValue),
                OffsetHigh = (int)(offset >> 32),
            };

            return LockFileEx(fileStream.SafeFileHandle,
                (exclusive ? LOCKFILE_EXCLUSIVE_LOCK : 0) + (failImmediately ? LOCKFILE_FAIL_IMMEDIATELY : 0),
                0, countLow, countHigh, ref overlapped);
        }
        else
        {
            return UnixLock(fileStream, offset, count, exclusive) == FileLockResult.Acquired;
        }
    }

    /// <summary>
    ///   Tells whether <see cref="TryAcquireFile"/> can lock byte ranges of a file between streams.
    /// </summary>
    /// <remarks>
    ///   Not on macOS and iOS, nor on the 9p file system (the Windows drives of WSL): there the shared <c>flock</c> that .NET puts on
    ///   each <see cref="FileStream"/> of the file blocks the byte-range locks of the other streams. <see cref="TryOpenLockedFile"/> works there.
    /// </remarks>
    public static bool SupportsByteRangeLocks(FileStream fileStream)
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
            return false;
        if (!OperatingSystem.IsLinux())
            return true;

        try
        {
            return new DriveInfo(fileStream.Name).DriveFormat != "9p";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Non-blocking lock acquisition that classifies failure for retry decisions.</summary>
    public static FileLockResult TryAcquireFile(FileStream fileStream, long offset, long count, bool exclusive)
    {
        if (Platform.Type == PlatformType.Android)
        {
            count = (count + offset > int.MaxValue) ? int.MaxValue - offset : count;
        }

        if (OperatingSystem.IsWindows())
        {
            var countLow = (uint)count;
            var countHigh = (uint)(count >> 32);

            var overlapped = new NativeOverlapped()
            {
                OffsetLow = (int)(offset & uint.MaxValue),
                OffsetHigh = (int)(offset >> 32),
            };

            if (LockFileEx(fileStream.SafeFileHandle,
                (exclusive ? LOCKFILE_EXCLUSIVE_LOCK : 0) | LOCKFILE_FAIL_IMMEDIATELY,
                0, countLow, countHigh, ref overlapped))
            {
                return FileLockResult.Acquired;
            }
            return Marshal.GetLastWin32Error() == ERROR_LOCK_VIOLATION
                ? FileLockResult.Contended
                : FileLockResult.Unsupported;
        }

        return UnixLock(fileStream, offset, count, exclusive);
    }

    /// <summary>
    ///   Unlocks a byte range of a file previously locked with <see cref="TryLockFile"/>.
    /// </summary>
    public static void TryUnlockFile(FileStream fileStream, long offset, long count)
    {
        if (Platform.Type == PlatformType.Android)
        {
            count = (count + offset > int.MaxValue) ? int.MaxValue - offset : count;
        }

        if (OperatingSystem.IsWindows())
        {
            var countLow = (uint)count;
            var countHigh = (uint)(count >> 32);

            var overlapped = new NativeOverlapped()
            {
                OffsetLow = (int)(offset & uint.MaxValue),
                OffsetHigh = (int)(offset >> 32),
            };

            if (!UnlockFileEx(fileStream.SafeFileHandle, 0, countLow, countHigh, ref overlapped))
            {
                throw new IOException("Couldn't unlock file.");
            }
        }
        else
        {
            UnixUnlock(fileStream, offset, count);
        }
    }

    /// <summary>
    ///   Opens a file so that the open stream locks the whole file until it is disposed, without waiting.
    /// </summary>
    /// <param name="path">The path of the file, created when it doesn't exist.</param>
    /// <param name="exclusive"><c>true</c> for an exclusive lock; <c>false</c> for a lock shared with other shared locks.</param>
    /// <returns>The stream that holds the lock, or <c>null</c> while another stream holds a lock that conflicts, in this process too.</returns>
    /// <remarks>
    ///   The lock is the share mode of the stream: on Unix, .NET takes it as a <c>flock</c>, which works on macOS and iOS too.
    ///   There it is no lock when the <c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c> environment variable is set.
    /// </remarks>
    public static FileStream? TryOpenLockedFile(string path, bool exclusive)
    {
        try
        {
            return exclusive
                ? new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)
                : new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (IOException e) when (e.HResult == LockedFileHResult)
        {
            return null;
        }
    }

    // The HResult of the IOException when another stream holds the file: ERROR_SHARING_VIOLATION on Windows, else the errno EWOULDBLOCK.
    private static readonly int LockedFileHResult = OperatingSystem.IsWindows() ? unchecked((int)0x80070020)
        : OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 11 : 35;

    /// <summary>
    ///   Lock on Unix: on Linux/Android, tries OFD locks first (per-handle, like Windows LockFileEx),
    ///   falls back to standard fcntl (per-process) if OFD is not supported.
    ///   Unsupported on macOS/iOS, as .NET's own FileStream.Lock is: fcntl takes its lock as a variadic argument,
    ///   which P/Invoke doesn't pass on Apple arm64, and the flock that .NET puts on each FileStream gets in the way.
    /// </summary>
    private static FileLockResult UnixLock(FileStream fileStream, long offset, long count, bool exclusive)
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
            return FileLockResult.Unsupported;

        int fd = fileStream.SafeFileHandle.DangerousGetHandle().ToInt32();

        var lockInfo = new Flock
        {
            l_type = exclusive ? F_WRLCK : F_RDLCK,
            l_whence = 0, // SEEK_SET
            l_start = offset,
            l_len = count,
            l_pid = 0, // required for OFD locks, ignored by standard fcntl
        };

        // On Linux/Android, try OFD locks first (per-handle byte-range locking)
        if (OperatingSystem.IsLinux() || Platform.Type == PlatformType.Android)
        {
            if (useOfdLocks != false)
            {
                // Always use non-blocking F_OFD_SETLK — blocking F_OFD_SETLKW can hang
                // indefinitely on some filesystems and in some contention scenarios.
                if (fcntl(fd, F_OFD_SETLK, ref lockInfo) == 0)
                {
                    useOfdLocks = true;
                    return FileLockResult.Acquired;
                }

                int errno = Marshal.GetLastWin32Error();
                if (errno == EINVAL && useOfdLocks == null)
                {
                    // OFD not supported by this kernel — fall through to standard fcntl
                    useOfdLocks = false;
                }
                else
                {
                    return (errno == EAGAIN || errno == EACCES) ? FileLockResult.Contended : FileLockResult.Unsupported;
                }
            }
        }

        // Standard fcntl (per-process) — fallback on old Linux kernels.
        // Always non-blocking to avoid hanging.
        if (fcntl(fd, F_SETLK, ref lockInfo) == 0)
            return FileLockResult.Acquired;
        int fallbackErrno = Marshal.GetLastWin32Error();
        return (fallbackErrno == EAGAIN || fallbackErrno == EACCES) ? FileLockResult.Contended : FileLockResult.Unsupported;
    }

    private static void UnixUnlock(FileStream fileStream, long offset, long count)
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
            return;

        int fd = fileStream.SafeFileHandle.DangerousGetHandle().ToInt32();

        var lockInfo = new Flock
        {
            l_type = F_UNLCK,
            l_whence = 0,
            l_start = offset,
            l_len = count,
            l_pid = 0,
        };

        // Unlock failure is silently ignored — the lock may not have been acquired
        // (e.g. unsupported filesystem, or TryLockFile returned false).
        int cmd = useOfdLocks == true ? F_OFD_SETLK : F_SETLK;
        _ = fcntl(fd, cmd, ref lockInfo);
    }
}
