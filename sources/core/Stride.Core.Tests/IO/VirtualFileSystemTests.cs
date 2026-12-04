using System.Collections.Concurrent;
using Stride.Core.IO;
using Xunit;

namespace Stride.Core.Tests.IO;

public class VirtualFileSystemTests
{
    [Fact]
    public void DirectorySeparatorChar_IsForwardSlash()
    {
        Assert.Equal('/', VirtualFileSystem.DirectorySeparatorChar);
    }

    [Fact]
    public void AltDirectorySeparatorChar_IsBackslash()
    {
        Assert.Equal('\\', VirtualFileSystem.AltDirectorySeparatorChar);
    }

    [Fact]
    public void GetTempFileName_ReturnsUniquePaths()
    {
        var temp1 = VirtualFileSystem.GetTempFileName();
        var temp2 = VirtualFileSystem.GetTempFileName();

        Assert.NotEqual(temp1, temp2);
        Assert.NotEmpty(temp1);
        Assert.NotEmpty(temp2);
    }

    [Fact]
    public void GetTempFileName_ContainsTmpAndExtension()
    {
        var temp = VirtualFileSystem.GetTempFileName();

        var fileName = Path.GetFileName(temp);
        Assert.Contains("tmp", fileName);
        Assert.EndsWith(".tmp", fileName);
    }

    [Fact]
    public void ApplicationBinary_IsNotNull()
    {
        Assert.NotNull(VirtualFileSystem.ApplicationBinary);
    }

    [Fact]
    public void ApplicationData_IsNotNull()
    {
        Assert.NotNull(VirtualFileSystem.ApplicationData);
    }

    [Fact]
    public void ApplicationCache_IsNotNull()
    {
        Assert.NotNull(VirtualFileSystem.ApplicationCache);
    }

    [Fact]
    public void Drive_IsNotNull()
    {
        Assert.NotNull(VirtualFileSystem.Drive);
    }

    [Fact]
    public void Combine_CombinesTwoPaths()
    {
        var result = VirtualFileSystem.Combine("/path1", "path2");

        Assert.Equal("/path1/path2", result);
    }

    [Fact]
    public void Combine_HandlesMultipleCalls()
    {
        var result = VirtualFileSystem.Combine(VirtualFileSystem.Combine("/path1", "path2"), "path3");

        Assert.Equal("/path1/path2/path3", result);
    }

    [Fact]
    public void Combine_HandlesTrailingSeparators()
    {
        var result = VirtualFileSystem.Combine("/path1/", "path2");

        Assert.Equal("/path1/path2", result);
    }

    [Fact]
    public void GetParentFolder_ReturnsParentPath()
    {
        var result = VirtualFileSystem.GetParentFolder("/path1/path2/file.txt");

        Assert.Equal("/path1/path2", result);
    }

    [Fact]
    public void GetParentFolder_WithRootPath_ReturnsEmptyOrNull()
    {
        var result = VirtualFileSystem.GetParentFolder("/");

        // Implementation may return either null or empty string
        Assert.True(string.IsNullOrEmpty(result));
    }

    [Fact]
    public void GetFileName_ReturnsFileName()
    {
        var result = VirtualFileSystem.GetFileName("/path1/path2/file.txt");

        Assert.Equal("file.txt", result);
    }

    [Fact]
    public void GetFileName_WithoutExtension_ReturnsFileName()
    {
        var result = VirtualFileSystem.GetFileName("/path1/path2/file");

        Assert.Equal("file", result);
    }

    [Fact]
    public void ApplicationRoaming_IsNotNull()
    {
        Assert.NotNull(VirtualFileSystem.ApplicationRoaming);
    }

    [Fact]
    public void ApplicationLocal_IsNotNull()
    {
        Assert.NotNull(VirtualFileSystem.ApplicationLocal);
    }

    [Fact]
    public void ApplicationTemporary_IsNotNull()
    {
        Assert.NotNull(VirtualFileSystem.ApplicationTemporary);
    }

    [Fact]
    public void AllDirectorySeparatorChars_ContainsBothSeparators()
    {
        Assert.Contains('/', VirtualFileSystem.AllDirectorySeparatorChars);
        Assert.Contains('\\', VirtualFileSystem.AllDirectorySeparatorChars);
        Assert.Equal(2, VirtualFileSystem.AllDirectorySeparatorChars.Length);
    }

    [Fact]
    public void ApplicationDatabasePath_HasCorrectValue()
    {
        Assert.Equal("/data/db", VirtualFileSystem.ApplicationDatabasePath);
    }

    [Fact]
    public void LocalDatabasePath_HasCorrectValue()
    {
        Assert.Equal("/local/db", VirtualFileSystem.LocalDatabasePath);
    }

    [Fact]
    public void ApplicationDatabaseIndexName_HasCorrectValue()
    {
        Assert.Equal("index", VirtualFileSystem.ApplicationDatabaseIndexName);
    }

    [Fact]
    public void ApplicationDatabaseIndexPath_HasCorrectValue()
    {
        Assert.Equal("/data/db/index", VirtualFileSystem.ApplicationDatabaseIndexPath);
    }

    [Fact]
    public void Combine_HandlesBackslashSeparator()
    {
        var result = VirtualFileSystem.Combine("/path1", "path2\\subpath");

        Assert.Contains("path1", result);
        Assert.Contains("path2", result);
    }

    [Fact]
    public void Combine_HandlesEmptySecondPath()
    {
        var result = VirtualFileSystem.Combine("/path1", "");

        Assert.Equal("/path1", result);
    }

    [Fact]
    public void GetParentFolder_WithDeepPath_ReturnsCorrectParent()
    {
        var result = VirtualFileSystem.GetParentFolder("/a/b/c/d/e/file.txt");

        Assert.Equal("/a/b/c/d/e", result);
    }

    [Fact]
    public void GetFileName_WithOnlyFileName_ReturnsFileName()
    {
        var result = VirtualFileSystem.GetFileName("file.txt");

        Assert.Equal("file.txt", result);
    }

    [Fact]
    public void FileExists_AndFileDelete_Work()
    {
        var tempPath = VirtualFileSystem.GetTempFileName();
        var testData = new byte[] { 1, 2, 3, 4, 5 };

        // Write data using OpenStream
        using (var stream = VirtualFileSystem.OpenStream(tempPath, VirtualFileMode.Create, VirtualFileAccess.Write))
        {
            stream.Write(testData, 0, testData.Length);
        }

        try
        {
            Assert.True(VirtualFileSystem.FileExists(tempPath));
        }
        finally
        {
            // Cleanup
            VirtualFileSystem.FileDelete(tempPath);
        }
    }

    [Fact]
    public void FileDelete_RemovesFile()
    {
        var tempPath = VirtualFileSystem.GetTempFileName();
        var testData = new byte[] { 1, 2, 3 };

        // Write data using OpenStream
        using (var stream = VirtualFileSystem.OpenStream(tempPath, VirtualFileMode.Create, VirtualFileAccess.Write))
        {
            stream.Write(testData, 0, testData.Length);
        }

        Assert.True(VirtualFileSystem.FileExists(tempPath));

        VirtualFileSystem.FileDelete(tempPath);

        Assert.False(VirtualFileSystem.FileExists(tempPath));
    }

    [Fact]
    public void Providers_CanBeRegisteredAndUnregisteredFromSeveralThreads()
    {
        // As test classes running in parallel do: each thread mounts, finds, lists and disposes providers of its own
        const int ThreadCount = 8;
        const int Rounds = 2000;
        var prefix = $"/vfs_race_{Guid.NewGuid():N}";
        var errors = new ConcurrentQueue<Exception>();
        var start = new Barrier(ThreadCount);

        var threads = Enumerable.Range(0, ThreadCount).Select(thread => new Thread(() =>
        {
            start.SignalAndWait();
            try
            {
                for (var round = 0; round < Rounds; round++)
                {
                    var rootPath = $"{prefix}_{thread}_{round}";
                    using var provider = new MemoryFileProvider(rootPath);
                    Assert.Same(provider, VirtualFileSystem.ResolveProvider(rootPath + "/file", true).Provider);
                    Assert.Contains(provider, VirtualFileSystem.Providers);
                }
            }
            catch (Exception e)
            {
                errors.Enqueue(e);
            }
        })).ToList();

        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();

        Assert.True(errors.IsEmpty, string.Join(Environment.NewLine, errors));
        Assert.DoesNotContain(VirtualFileSystem.Providers, x => x.RootPath?.StartsWith(prefix, StringComparison.Ordinal) == true);
    }

    [Fact]
    public void ResolveProvider_FindsTheDeepestMountPoint()
    {
        var root = $"/vfs_resolve_{Guid.NewGuid():N}";
        using var outer = new MemoryFileProvider(root);
        using var inner = new MemoryFileProvider(root + "/a/b");

        Check(inner, "c/file", root + "/a/b/c/file", false);
        Check(outer, "a/file", root + "/a/file", false);
        Check(inner, "", root + "/a/b", true);
        Check(outer, "a/b", root + "/a/b", false);
        Check(inner, "", root + "/a/b/", false);
        Check(inner, "file", (root + "/a/b/file").Replace('/', '\\'), false);
        Assert.Null(VirtualFileSystem.ResolveProviderUnsafe(root + "_other/file", true).Provider);

        static void Check(IVirtualFileProvider provider, string expectedPath, string path, bool resolveTop)
        {
            var result = VirtualFileSystem.ResolveProvider(path, resolveTop);
            Assert.Same(provider, result.Provider);
            Assert.Equal(expectedPath, result.Path);
        }
    }

    [Fact]
    public void ResolveProvider_AllocatesOnlyThePathItReturns()
    {
        var root = $"/vfs_alloc_{Guid.NewGuid():N}";
        using var provider = new MemoryFileProvider(root + "/a/b");
        var mountPoint = root + "/a/b";
        var unmounted = root + "_other/c/d/e/file";

        for (var pass = 0; pass < 2; pass++)
        {
            // The first pass warms up the code
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var top = VirtualFileSystem.ResolveProviderUnsafe(mountPoint, true);
            var none = VirtualFileSystem.ResolveProviderUnsafe(unmounted, true);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

            Assert.Same(provider, top.Provider);
            Assert.Null(none.Provider);
            if (pass == 1)
                Assert.Equal(0, allocated);
        }
    }

    [Fact]
    public void OpenStream_CanReadWrittenData()
    {
        var tempPath = VirtualFileSystem.GetTempFileName();
        var testData = new byte[] { 10, 20, 30, 40 };

        try
        {
            // Write data
            using (var writeStream = VirtualFileSystem.OpenStream(tempPath, VirtualFileMode.Create, VirtualFileAccess.Write))
            {
                writeStream.Write(testData, 0, testData.Length);
            }

            // Read data back
            using (var readStream = VirtualFileSystem.OpenStream(tempPath, VirtualFileMode.Open, VirtualFileAccess.Read))
            {
                var readData = new byte[testData.Length];
                readStream.ReadExactly(readData);

                Assert.Equal(testData, readData);
            }
        }
        finally
        {
            VirtualFileSystem.FileDelete(tempPath);
        }
    }
}
