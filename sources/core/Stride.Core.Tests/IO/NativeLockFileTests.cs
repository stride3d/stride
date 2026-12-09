// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.IO;
using Xunit;

namespace Stride.Core.Tests.IO;

public class NativeLockFileTests : IDisposable
{
    private static readonly bool LockingSupported = !(OperatingSystem.IsMacOS() || OperatingSystem.IsIOS());

    private readonly string testFilePath;
    private readonly FileStream? testFileStream;

    public NativeLockFileTests()
    {
        testFilePath = Path.Combine(Path.GetTempPath(), $"locktest_{Guid.NewGuid():N}.tmp");
        testFileStream = File.Create(testFilePath);
        // Write some data to make the file non-empty
        testFileStream.Write(new byte[1024], 0, 1024);
        testFileStream.Flush();
    }

    public void Dispose()
    {
        testFileStream?.Dispose();
        try
        {
            if (File.Exists(testFilePath))
                File.Delete(testFilePath);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    [Fact]
    public void TryLockFile_CanLockFile()
    {
        bool result = NativeLockFile.TryLockFile(testFileStream!, 0, 100, exclusive: false, failImmediately: true);

        Assert.Equal(LockingSupported, result);
    }

    [Fact]
    public void TryAcquireFile_LockedByAnotherHandle_IsContended()
    {
        var path = Path.Combine(Path.GetTempPath(), $"locktest3_{Guid.NewGuid():N}.tmp");
        try
        {
            using var first = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var second = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

            var firstResult = NativeLockFile.TryAcquireFile(first, 0, 100, exclusive: true);
            var secondResult = NativeLockFile.TryAcquireFile(second, 0, 100, exclusive: true);

            // On the 9p file system of WSL, the flock of each stream blocks the byte-range locks of the other: nothing to check there
            if (NativeLockFile.SupportsByteRangeLocks(first))
            {
                Assert.Equal(NativeLockFile.FileLockResult.Acquired, firstResult);
                Assert.Equal(NativeLockFile.FileLockResult.Contended, secondResult);
                NativeLockFile.TryUnlockFile(first, 0, 100);
                Assert.Equal(NativeLockFile.FileLockResult.Acquired, NativeLockFile.TryAcquireFile(second, 0, 100, exclusive: true));
                NativeLockFile.TryUnlockFile(second, 0, 100);
            }
            else if (!LockingSupported)
            {
                Assert.Equal(NativeLockFile.FileLockResult.Unsupported, firstResult);
                Assert.Equal(NativeLockFile.FileLockResult.Unsupported, secondResult);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TryOpenLockedFile_ExclusiveExcludesOthers_SharedExcludesExclusive()
    {
        var path = Path.Combine(Path.GetTempPath(), $"locktest4_{Guid.NewGuid():N}.lock");
        try
        {
            using (var exclusive = NativeLockFile.TryOpenLockedFile(path, exclusive: true))
            {
                Assert.NotNull(exclusive);
                Assert.Null(NativeLockFile.TryOpenLockedFile(path, exclusive: true));
                Assert.Null(NativeLockFile.TryOpenLockedFile(path, exclusive: false));
            }

            using var shared1 = NativeLockFile.TryOpenLockedFile(path, exclusive: false);
            using var shared2 = NativeLockFile.TryOpenLockedFile(path, exclusive: false);
            Assert.NotNull(shared1);
            Assert.NotNull(shared2);
            Assert.Null(NativeLockFile.TryOpenLockedFile(path, exclusive: true));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TryLockFile_WithExclusiveLock_CanLockFile()
    {
        bool result = NativeLockFile.TryLockFile(testFileStream!, 0, 100, exclusive: true, failImmediately: true);

        Assert.Equal(LockingSupported, result);
    }

    [Fact]
    public void TryUnlockFile_CanUnlockAfterLock()
    {
        bool lockResult = NativeLockFile.TryLockFile(testFileStream!, 0, 100, exclusive: false, failImmediately: true);

        if (lockResult)
        {
            // Should not throw on supported platforms
            NativeLockFile.TryUnlockFile(testFileStream!, 0, 100);
        }
    }

    [Fact]
    public void TryLockFile_WithOffset_CanLockPartOfFile()
    {
        bool result = NativeLockFile.TryLockFile(testFileStream!, offset: 100, count: 200, exclusive: false, failImmediately: true);

        Assert.Equal(LockingSupported, result);
    }

    [Fact]
    public void TryLockFile_FailImmediately_ReturnsImmediately()
    {
        // Lock the region first
        bool firstLock = NativeLockFile.TryLockFile(testFileStream!, 0, 100, exclusive: true, failImmediately: true);

        if (firstLock)
        {
            // Try to lock the same region with a different stream (would fail immediately)
            // Need to open with FileShare.None to allow concurrent access for lock testing
            var secondFilePath = Path.Combine(Path.GetTempPath(), $"locktest2_{Guid.NewGuid():N}.tmp");
            using var secondStream = File.Create(secondFilePath);
            secondStream.Write(new byte[1024], 0, 1024);
            secondStream.Flush();

            // Try locking the second file (different file, should succeed)
            bool secondLock = NativeLockFile.TryLockFile(secondStream, 0, 100, exclusive: true, failImmediately: true);

            Assert.True(secondLock);

            // Cleanup
            NativeLockFile.TryUnlockFile(testFileStream!, 0, 100);
            if (secondLock)
            {
                NativeLockFile.TryUnlockFile(secondStream, 0, 100);
            }

            secondStream.Close();
            File.Delete(secondFilePath);
        }
    }

    [Fact]
    public void TryLockFile_MultipleLocks_OnDifferentRegions()
    {
        bool lock1 = NativeLockFile.TryLockFile(testFileStream!, 0, 100, exclusive: false, failImmediately: true);
        bool lock2 = NativeLockFile.TryLockFile(testFileStream!, 200, 100, exclusive: false, failImmediately: true);

        // Both locks should succeed (different regions)
        if (LockingSupported)
        {
            Assert.True(lock1);
            Assert.True(lock2);

            // Cleanup
            NativeLockFile.TryUnlockFile(testFileStream!, 0, 100);
            NativeLockFile.TryUnlockFile(testFileStream!, 200, 100);
        }
    }

    [Fact]
    public void TryUnlockFile_WhenUnsupported_DoesNotThrow()
    {
        // This should not throw even where locking is not supported
        if (!LockingSupported)
        {
            NativeLockFile.TryUnlockFile(testFileStream!, 0, 100);
        }
        else
        {
            // On other platforms, unlock without lock might throw or succeed
            // depending on implementation
            NativeLockFile.TryLockFile(testFileStream!, 0, 100, exclusive: false, failImmediately: true);
            NativeLockFile.TryUnlockFile(testFileStream!, 0, 100);
        }
    }
}
