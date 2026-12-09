// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using Xunit;
using Stride.Core.IO;
using Stride.Core.Serialization;

namespace Stride.Core.Tests;

[DataSerializerGlobal(null, typeof(KeyValuePair<int, int>))]
public class TestStore
{
    [Fact]
    public void ListSimple()
    {
        using var tempFile = new TemporaryFile();
        using var store2 = new ListStore<int>(VirtualFileSystem.OpenStream(tempFile.Path, VirtualFileMode.OpenOrCreate, VirtualFileAccess.ReadWrite, VirtualFileShare.ReadWrite));
        using var store1 = new ListStore<int>(VirtualFileSystem.OpenStream(tempFile.Path, VirtualFileMode.OpenOrCreate, VirtualFileAccess.ReadWrite, VirtualFileShare.ReadWrite));
        store1.UseTransaction = true;

        // Add a value to store2 and saves it
        store2.AddValue(1);
        store2.Save();

        // Add a value to store1 without saving
        store1.AddValue(2);
        Assert.Equal<int[]>([2], store1.GetValues());

        // Check that store1 contains value from store2 first
        store1.LoadNewValues();
        Assert.Equal<int[]>([1, 2], store1.GetValues());

        // Save and check that results didn't change
        store1.Save();
        Assert.Equal<int[]>([1, 2], store1.GetValues());
    }

    [Fact]
    public void DictionarySimple()
    {
        using var tempFile = new TemporaryFile();
        using var store1 = new DictionaryStore<int, int>(VirtualFileSystem.OpenStream(tempFile.Path, VirtualFileMode.OpenOrCreate, VirtualFileAccess.ReadWrite, VirtualFileShare.ReadWrite));
        using var store2 = new DictionaryStore<int, int>(VirtualFileSystem.OpenStream(tempFile.Path, VirtualFileMode.OpenOrCreate, VirtualFileAccess.ReadWrite, VirtualFileShare.ReadWrite));
        store1.UseTransaction = true;

        // Check successive sets
        store1[1] = 1;
        Assert.Equal(1, store1[1]);

        store1[1] = 2;
        Assert.Equal(2, store1[1]);

        // Check saving (before and after completion)
        store1.Save();
        Assert.Equal(2, store1[1]);
        Assert.Equal(2, store1[1]);

        // Check set after save
        store1[1] = 3;
        Assert.Equal(3, store1[1]);

        // Check loading from another store
        store2.LoadNewValues();
        Assert.Equal(2, store2[1]);

        // Concurrent changes
        store1[1] = 5;
        store2[1] = 6;
        // Write should be scheduled for save immediately since dictionaryStore2 doesn't use transaction
        store2[2] = 6;

        // Check intermediate state (should get new value for 2, but keep intermediate non-saved value for 1)
        store1.LoadNewValues();
        Assert.Equal(5, store1[1]);
        Assert.Equal(6, store1[2]);

        // Check after save/reload, both stores should be synchronized
        store1.Save();
        store2.LoadNewValues();
        Assert.Equal(store2[1], store1[1]);
        Assert.Equal(store2[2], store1[2]);
    }

    [Fact]
    public void ConcurrentWritersKeepEveryEntry()
    {
        const int WriterCount = 2;
        const int EntriesPerWriter = 500;
        using var tempFile = new TemporaryFile();
        try
        {
            // Each writer has a stream of its own, as two processes have
            var writers = Enumerable.Range(0, WriterCount).Select(writer => Task.Run(() =>
            {
                using var store = new DictionaryStore<int, int>(VirtualFileSystem.OpenStream(tempFile.Path, VirtualFileMode.OpenOrCreate, VirtualFileAccess.ReadWrite, VirtualFileShare.ReadWrite));
                for (int i = 0; i < EntriesPerWriter; i++)
                    store[writer * EntriesPerWriter + i] = i;
            })).ToArray();
            Task.WaitAll(writers);

            using var reader = new DictionaryStore<int, int>(VirtualFileSystem.OpenStream(tempFile.Path, VirtualFileMode.Open, VirtualFileAccess.Read, VirtualFileShare.ReadWrite));
            reader.LoadNewValues();
            var keys = reader.GetValues().Select(x => x.Key).Order().ToArray();
            Assert.Equal(Enumerable.Range(0, WriterCount * EntriesPerWriter), keys);
        }
        finally
        {
            // The side lock file, where byte-range locks don't work: next to the file on disk, whose path isn't its VFS path
            File.Delete(VirtualFileSystem.GetAbsolutePath(tempFile.Path) + ".lock");
        }
    }
}
