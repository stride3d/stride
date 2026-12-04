// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;
using Stride.Core.Windows;

namespace Stride.Core.Design.Tests;

public class TestFileLock
{
    [Fact]
    public void TestFilelockWait()
    {
        bool flag;

        // Creating lock in current directory.
        using (var mutex = FileLock.Wait("something.lock"))
        {
        }

        // Explicitely creating lock in current directory.
        var dir = Directory.GetCurrentDirectory();
        using (var mutex = FileLock.Wait(Path.Combine(dir, "something.lock")))
        {
        }

        // Creating lock in a directory that does not yet exist, it should throw an exception.
        flag = false;
        var guidDir = Path.Combine(dir, Guid.NewGuid().ToString());
        try
        {
            using var mutex = FileLock.Wait(Path.Combine(guidDir, "something.lock"));
            // This should never happen. So throw an exception and make sure it is not caught by our catch below.
            flag = true;
            Assert.Fail("Cannot create a file lock if parent directory does not exist.");
        }
        catch (Exception) when (!flag)
        {
        }

        // Create lock in a directory that exists.
        Directory.CreateDirectory(guidDir);
        using (var mutex = FileLock.Wait(Path.Combine(dir, guidDir, "something.lock")))
        {
        }

        // Delete our temporary directory.
        Directory.Delete(guidDir, true);
    }

    [Fact]
    public void TestFileLockTryLockContends()
    {
        var path = Path.Combine(Path.GetTempPath(), $"filelock_{Guid.NewGuid():N}.lock");
        try
        {
            using (var first = FileLock.TryLock(path))
            {
                Assert.NotNull(first);
                Assert.Null(FileLock.TryLock(path));
            }

            using var second = FileLock.TryLock(path);
            Assert.NotNull(second);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TestFileLockWaitsForRelease()
    {
        var path = Path.Combine(Path.GetTempPath(), $"filelock_{Guid.NewGuid():N}.lock");
        try
        {
            var first = FileLock.TryLock(path);
            Assert.NotNull(first);

            var waiting = Task.Run(() => FileLock.Wait(path));
            await Task.Delay(500);
            Assert.False(waiting.IsCompleted);

            first.Dispose();
            using var second = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(second);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
