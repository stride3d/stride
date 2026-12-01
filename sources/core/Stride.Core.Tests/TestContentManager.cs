// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;
using Stride.Core.IO;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Core.Storage;

namespace Stride.Core.Tests;

[ReferenceSerializer]
[DataSerializerGlobal(typeof(ReferenceSerializer<A>), Profile = "Content")]
[DataSerializerGlobal(typeof(ReferenceSerializer<B>), Profile = "Content")]
[DataSerializerGlobal(typeof(ReferenceSerializer<C>), Profile = "Content")]
[DataSerializerGlobal(typeof(ReferenceSerializer<D>), Profile = "Content")]
[Collection("Non-Parallel Collection")]
public class TestContentManager
{
    [ContentSerializer(typeof(DataContentSerializer<A>))]
    [DataContract]
    public class A
    {
        public int I;
    }

    [ContentSerializer(typeof(DataContentSerializer<B>))]
    [DataContract]
    public class B
    {
        public A A;
        public int I;
    }

    [ContentSerializer(typeof(DataContentSerializer<C>))]
    [DataContract]
    public class C : ComponentBase, IContentData
    {
        public int I { get; set; }

        public C Child { get; set; }

        public D Child2 { get; set; }

        public string Url { get; set; }
    }

    [ContentSerializer(typeof(D.Serializer))]
    [DataContract]
    public class D : ComponentBase
    {
        public D(int a)
        {
        }

        class Serializer : ContentSerializerBase<D>
        {
            public override void Serialize(ContentSerializerContext context, SerializationStream stream, D obj)
            {
                if (context.Mode == ArchiveMode.Deserialize)
                {
                    obj = new D(12);
                }
            }
        }
    }

    [DataContract]
    public class E
    {
        public int I;
        public float F;
        public string S;
        public Guid G;
        public List<int> L;
    }

    private static DatabaseFileProviderService CreateDatabaseProvider()
    {
        VirtualFileSystem.CreateDirectory(VirtualFileSystem.ApplicationDatabasePath);
        return new DatabaseFileProviderService(new DatabaseFileProvider(ContentIndexMap.NewTool(VirtualFileSystem.ApplicationDatabaseIndexName), new ObjectDatabase(VirtualFileSystem.ApplicationDatabasePath, VirtualFileSystem.ApplicationDatabaseIndexName)));
    }

    [Fact]
    public void Simple()
    {
        var a1 = new A { I = 18 };

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        assetManager1.Save("test", a1);

        // Use same asset manager
        var a2 = assetManager1.Load<A>("test");

        Assert.Equal(a1, a2);

        // Use new asset manager
        var a3 = assetManager2.Load<A>("test");

        Assert.NotEqual(a3, a1);
        Assert.Equal(a1.I, a3.I);
    }

    [Fact]
    public void SimpleWithContentReference()
    {
        var b1 = new B
        {
            A = new A { I = 18 }
        };

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        assetManager1.Save("test", b1);

        // Use new asset manager
        var b2 = assetManager2.Load<B>("test");

        Assert.NotEqual(b2, b1);
        Assert.Equal(b1.A.I, b2.A.I);
    }

    [Fact]
    public void SimpleWithContentReferenceShared()
    {
        var b1 = new B
        {
            I = 12,
            A = new A { I = 18 }
        };
        var b2 = new B { I = 13, A = b1.A };

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        assetManager1.Save("b1", b1);
        assetManager1.Save("b2", b2);

        // Use new asset manager
        var b1Loaded = assetManager2.Load<B>("b1");
        var b2Loaded = assetManager2.Load<B>("b2");

        Assert.NotEqual(b2Loaded, b1Loaded);
        Assert.Equal(b1Loaded.A, b2Loaded.A);
    }

    [Fact]
    public void SimpleLoadData()
    {
        var b1 = new B
        {
            A = new A { I = 18 }
        };

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);
        var assetManager3 = new ContentManager(databaseProvider);

        assetManager1.Save("test", b1);

        // Use new asset manager
        var b2 = assetManager2.Load<B>("test");

        Assert.NotEqual(b2, b1);
        Assert.Equal(b1.A.I, b2.A.I);

        // Try to load without references
        var b3 = assetManager3.Load<B>("test", new ContentManagerLoaderSettings { LoadContentReferences = false });

        Assert.NotEqual(b3, b1);

        // b3.A should be null
        Assert.Null(b3.A);
    }

    [Fact]
    public void VerifyLoadedData()
    {
        var b1 = new B
        {
            A = new A { I = 18 }
        };

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        const string b1Name = "test";
        assetManager1.Save(b1Name, b1);
        var b2 = assetManager2.Load<B>(b1Name);

        //verify asset is loaded
        Assert.True(assetManager2.IsLoaded(b1Name));

        //verify the b2 object matches the url lookup and returns true
        Assert.True(assetManager2.TryGetAssetUrl(b2, out var urlResult));
        Assert.Equal(b1Name, urlResult);
    }

    [Fact]
    public void UnloadByUrlReference()
    {
        const string url = "reference-unload";
        var databaseProvider = CreateDatabaseProvider();
        new ContentManager(databaseProvider).Save(url, new A { I = 18 });
        var manager = new ContentManager(databaseProvider);
        IContentManager contentManager = manager;
        var reference = new UrlReference<A>(url);

        contentManager.Load(reference);
        contentManager.Load(reference);

        contentManager.Unload(reference);
        Assert.True(contentManager.IsLoaded(reference));

        contentManager.Unload(reference);
        Assert.False(contentManager.IsLoaded(reference));

        var asset = manager.Load(reference);
        manager.Load(reference);

        Assert.Throws<InvalidOperationException>(() => manager.Unload((object)reference));

        manager.Unload(reference);
        Assert.True(manager.IsLoaded(reference));

        manager.Unload(asset);
        Assert.False(manager.IsLoaded(reference));
    }

    [Fact]
    public void SimpleReloadData()
    {
        var a1 = new A { I = 18 };
        var a2 = new A { I = 20 };

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        assetManager1.Save("a1", a1);
        assetManager1.Save("a2", a2);

        // Try reloading an object that is not loaded
        Assert.False(assetManager2.Reload(a1));

        // Try reloading an object that is loaded
        var a1Loaded = assetManager2.Load<A>("a1");
        Assert.True(assetManager2.Reload(a1Loaded));

        // a1Loaded should have I=18 value from a1
        Assert.Equal(18, a1Loaded.I);

        // Try reloading to replace a1Loaded asset with a2
        Assert.True(assetManager2.Reload(a1Loaded, "a2"));

        // a1Loaded should now have I=20 value from a2
        Assert.Equal(20, a1Loaded.I);
    }

    [Fact]
    public void SimpleSaveData()
    {
        var b1 = new B();
        b1.A = new A { I = 18 };

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        assetManager1.Save("test", b1);

        Assert.NotNull(AttachedReferenceManager.GetUrl(b1.A));

        var b2 = new B
        {
            A = new A()
        };
        var attachedReference = AttachedReferenceManager.GetOrCreateAttachedReference(b2.A);
        attachedReference.Url = AttachedReferenceManager.GetUrl(b1.A);
        attachedReference.IsProxy = true;
        assetManager1.Save("test2", b2);

        var b3 = assetManager2.Load<B>("test2");
        Assert.Equal(b1.A.I, b3.A.I);
    }

    [Fact]
    public void RootedUrl()
    {
        // Namespaced packages use rooted URLs (/Package/Path); they must round-trip as plain index keys.
        var c1 = new C { I = 16, Child = new C { I = 32 } };
        AttachedReferenceManager.SetUrl(c1.Child, "/MyGame/Sub/child");

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        assetManager1.Save("/MyGame/Sub/c1", c1);

        Assert.True(databaseProvider.FileProvider.FileExists("/MyGame/Sub/c1"));

        var c1Copy = assetManager2.Load<C>("/MyGame/Sub/c1");
        Assert.Equal(16, c1Copy.I);
        Assert.Equal(32, c1Copy.Child.I);

        Assert.True(assetManager2.TryGetAssetUrl(c1Copy, out var url));
        Assert.Equal("/MyGame/Sub/c1", url);

        var childCopy = assetManager2.Load<C>("/MyGame/Sub/child");
        Assert.Equal(32, childCopy.I);
    }

    [Fact]
    public void UrlAlias()
    {
        // Bare URL resolves through the shipped alias table to the rooted URL,
        // rooted before caching so both spellings share one instance.
        var a1 = new A { I = 18 };

        VirtualFileSystem.CreateDirectory(VirtualFileSystem.ApplicationDatabasePath);
        var aliasesUrl = VirtualFileSystem.ApplicationDatabasePath + "/aliases";
        using (var stream = VirtualFileSystem.OpenStream(aliasesUrl, VirtualFileMode.Create, VirtualFileAccess.Write))
        using (var writer = new StreamWriter(stream))
            writer.Write("Sub/a|/MyGame/Sub/a\n");

        try
        {
            var databaseProvider = CreateDatabaseProvider();
            var assetManager = new ContentManager(databaseProvider);
            assetManager.Save("/MyGame/Sub/a", a1);

            Assert.True(assetManager.Exists("Sub/a"));

            var viaAlias = assetManager.Load<A>("Sub/a");
            var viaCanonical = assetManager.Load<A>("/MyGame/Sub/a");
            Assert.Same(viaCanonical, viaAlias);
            Assert.Equal(18, viaAlias.I);
            Assert.True(assetManager.IsLoaded("Sub/a"));
            Assert.True(assetManager.IsLoaded("/MyGame/Sub/a"));

            assetManager.Unload("Sub/a");
            assetManager.Unload(viaCanonical);
        }
        finally
        {
            VirtualFileSystem.FileDelete(aliasesUrl);
        }
    }

    [Fact]
    public void DataContentSerializerHelperFirstUseOnTwoThreads()
    {
        var source = new E { I = 18, F = 2.5f, S = "e", G = Guid.NewGuid(), L = [1, 2, 3] };
        var memoryStream = new MemoryStream();
        var writer = new BinarySerializationWriter(memoryStream);
        new DataContentSerializerHelper<E>().Serialize(new ContentSerializerContext("e", ArchiveMode.Serialize, null!), writer, source);
        writer.Flush();
        var data = memoryStream.ToArray();

        // Each round gives both threads a new helper, released at the same time on its first use.
        const int Rounds = 2000;
        DataContentSerializerHelper<E> helper = null!;
        using var barrier = new Barrier(2, _ => helper = new DataContentSerializerHelper<E>());
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        void Load()
        {
            for (var round = 0; round < Rounds; round++)
            {
                barrier.SignalAndWait();
                try
                {
                    var loaded = new E();
                    var reader = new BinarySerializationReader(new MemoryStream(data));
                    helper.Serialize(new ContentSerializerContext("e", ArchiveMode.Deserialize, null!), reader, loaded);
                    Assert.Equal(source.S, loaded.S);
                    Assert.Equal(source.L, loaded.L);
                }
                catch (Exception e)
                {
                    // Keep going, so that the other thread does not wait at the barrier forever.
                    errors.Enqueue(e);
                }
            }
        }

        var threads = new[] { new Thread(Load), new Thread(Load) };
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();

        Assert.True(errors.IsEmpty, $"{errors.Count} of {2 * Rounds} loads failed, first: {errors.FirstOrDefault()}");
    }

    [Fact]
    public void LifetimeShared()
    {
        var c1 = new C { I = 16 };
        var c2 = new C { I = 18 };
        c1.Child = new C { I = 32 };
        c2.Child = c1.Child;

        AttachedReferenceManager.SetUrl(c1.Child, "cchild");

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        assetManager1.Save("c1", c1);
        assetManager1.Save("c2", c2);

        var c1Copy = assetManager2.Load<C>("c1");
        var c2Copy = assetManager2.Load<C>("c2");
        var c1ChildCopy = assetManager2.Load<C>("cchild");

        assetManager2.Unload(c1Copy);

        // Check that everything is properly unloaded
        Assert.Equal(0, ((IReferencable)c1Copy).ReferenceCount);
        Assert.Equal(1, ((IReferencable)c2Copy).ReferenceCount);
        Assert.Equal(1, ((IReferencable)c1ChildCopy).ReferenceCount);

        assetManager2.Unload(c2Copy);

        // Check that everything is properly unloaded
        Assert.Equal(0, ((IReferencable)c2Copy).ReferenceCount);
        Assert.Equal(1, ((IReferencable)c1ChildCopy).ReferenceCount);

        assetManager2.Unload(c1ChildCopy);

        // Check that everything is properly unloaded
        Assert.Equal(0, ((IReferencable)c1ChildCopy).ReferenceCount);
    }

    [Fact]
    public void LifetimeCycles()
    {
        var c1 = new C { I = 18 };
        var c2 = new C { I = 20 };
        c1.Child = c2;
        c2.Child = c1;

        var databaseProvider = CreateDatabaseProvider();
        var assetManager1 = new ContentManager(databaseProvider);
        var assetManager2 = new ContentManager(databaseProvider);

        assetManager1.Save("c1", c1);

        var c1Copy = assetManager2.Load<C>("c1");
        Assert.Equal(1, ((IReferencable)c1Copy).ReferenceCount);
        Assert.Equal(1, ((IReferencable)c1Copy.Child).ReferenceCount);

        assetManager2.Unload(c1Copy);
        Assert.Equal(0, ((IReferencable)c1Copy).ReferenceCount);
        Assert.Equal(0, ((IReferencable)c1Copy.Child).ReferenceCount);
    }
}
