using System.Runtime.ExceptionServices;
using Stride.Assets;
using Stride.Assets.Materials;
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Compiler;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Rendering.Materials;

namespace Stride.Core.Assets.Tests.Compilers;

public class TestBuildDependencyManager : CompilerTestBase
{
    [Fact]
    public void TestCompileAsset()
    {
        var package = new Package();
        // ReSharper disable once UnusedVariable - we need a package session to compile
        var packageSession = new PackageSession(package);
        var otherAssets = new List<AssetItem>
        {
            new("asset5", new MyAsset5(), package),
            new("asset6", new MyAsset6(), package),
            new("asset7", new MyAsset7(), package),
        };
        otherAssets.ForEach(x => package.Assets.Add(x));

        var compileAssetReference = new MyAsset2
        {
            CompileAssetReference = CreateRef<MyContent5>(otherAssets[0]),
            CompileContentReference = CreateRef<MyContent6>(otherAssets[1]),
            CompileRuntimeReference = CreateRef<MyContent7>(otherAssets[2]),
        };
        var assetItem = new AssetItem("asset2", compileAssetReference, package);
        package.Assets.Add(assetItem);

        var asset = new MyAsset1 { CompileAssetReference = CreateRef<MyContent2>(assetItem) };
        assetItem = new AssetItem("asset1", asset, package);
        package.Assets.Add(assetItem);
        package.RootAssets.Add(new AssetReference(assetItem.Id, assetItem.Location));

        // Create context
        var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };
        // Builds the project
        Exception? ex = null;
        MyAsset1Compiler.AssertFunc = (url, ass, pkg) =>
        {
            // Nothing must have been compiled before
            AssertInThread(ref ex, () => Assert.Empty(TestCompilerBase.CompiledAssets));
        };

        var assetBuilder = new PackageCompiler(new RootPackageAssetEnumerator(package));
        var assetBuildResult = assetBuilder.Prepare(context);
        // Since MyAsset2 is a CompileAsset reference, it should not be compiled, so we should have only 1 asset (MyAsset1) to compile.
        Assert.Equal(1, assetBuildResult.BuildSteps.Count);
        var buildPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var builder = new Builder(GlobalLogger.GetLogger("Test"), buildPath, "");
        builder.Root.Add(assetBuildResult.BuildSteps);
        builder.Run(Builder.Mode.Build, false);
        RethrowAssertsFromThread(ex);
    }

    [Fact]
    public void TestCompileContent()
    {
        var package = new Package();
        // ReSharper disable once UnusedVariable - we need a package session to compile
        var packageSession = new PackageSession(package);
        var otherAssets = new List<AssetItem>
        {
            new("asset8", new MyAsset8(), package),
            new("asset9", new MyAsset9(), package),
            new("asset10", new MyAsset10(), package),
        };
        otherAssets.ForEach(x => package.Assets.Add(x));

        var compileAssetReference = new MyAsset3
        {
            CompileAssetReference = CreateRef<MyContent8>(otherAssets[0]),
            CompileContentReference = CreateRef<MyContent9>(otherAssets[1]),
            CompileRuntimeReference = CreateRef<MyContent10>(otherAssets[2]),
        };
        var asset3 = new AssetItem("asset3", compileAssetReference, package);
        package.Assets.Add(asset3);

        var asset = new MyAsset1 { CompileContentReference = CreateRef<MyContent3>(asset3) };
        var assetItem = new AssetItem("asset1", asset, package);
        package.Assets.Add(assetItem);
        package.RootAssets.Add(new AssetReference(assetItem.Id, assetItem.Location));

        // Create context
        var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };

        Exception? ex = null;
        MyAsset1Compiler.AssertFunc = (url, ass, pkg) =>
        {
            AssertInThread(ref ex, () => Assert.Single(TestCompilerBase.CompiledAssets));
            AssertInThread(ref ex, () => Assert.Equal(asset3.Id, TestCompilerBase.CompiledAssets.First().Id));
        };

        var assetBuilder = new PackageCompiler(new RootPackageAssetEnumerator(package));
        var assetBuildResult = assetBuilder.Prepare(context);
        // Since MyAsset3 is a CompileContent reference, it should be compiled, so we should have only 2 asset (MyAsset1 and MyAsset3) to compile.
        Assert.Equal(2, assetBuildResult.BuildSteps.Count);
        var buildPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var builder = new Builder(GlobalLogger.GetLogger("Test"), buildPath, "");
        builder.Root.Add(assetBuildResult.BuildSteps);
        builder.Run(Builder.Mode.Build, false);
        RethrowAssertsFromThread(ex);
    }

    [Fact]
    public void TestCompileMaterialWithDependency()
    {
        var package = new Package { FullPath = new UFile(@"C:\Projects\Package.sdpkg") };
        // ReSharper disable once UnusedVariable - we need a package session to compile
        var packageSession = new PackageSession(package);
        var gameSettingsAsset = new GameSettingsAsset { Defaults = { new RenderingSettings() } };
        var diffuseAssetA = new AssetItem("Diffuse Asset A", new DiffuseFeatureAsset(), package);
        var diffuseAssetB = new AssetItem("Diffuse Asset B", new DiffuseFeatureAsset(), package);
        var matAssetA = new AssetItem("Material Asset A", new MaterialAsset
        {
            Attributes =
            {
                Diffuse = CreateRef<DiffuseFeatureContent>(diffuseAssetA)
            }, 
        }, package);
        var matAssetB = new AssetItem("Material Asset B", new MaterialAsset
        {
            Attributes =
            {
                Diffuse = CreateRef<DiffuseFeatureContent>(diffuseAssetB)
            }, 
            Layers =
            {
                new()
                {
                    Material = CreateRef<Material>(matAssetA)
                }
            }
        }, package);
        var otherAssets = new List<AssetItem>
        {
            diffuseAssetA,
            diffuseAssetB,
            matAssetA,
            matAssetB
        };
        otherAssets.ForEach(x => package.Assets.Add(x));
        package.RootAssets.Add(new AssetReference(matAssetB.Id, matAssetB.Location));

        // Create context
        var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };
        context.SetGameSettingsAsset(gameSettingsAsset);
        // Builds the project
        Exception? ex = null;
        DiffuseFeatureContent.AssertFunc = generatorContext =>
        {
            // Diffuse assets must have been compiled before
            try
            {
                Assert.Contains(diffuseAssetA, TestCompilerBase.CompiledAssets);
                Assert.Contains(diffuseAssetB, TestCompilerBase.CompiledAssets);
            }
            catch (Exception e)
            {
                ex = e;
            }
        };

        var assetBuilder = new PackageCompiler(new RootPackageAssetEnumerator(package));
        var assetBuildResult = assetBuilder.Prepare(context);
        Assert.Equal(3, assetBuildResult.BuildSteps.Count);
        var buildPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var builder = new Builder(GlobalLogger.GetLogger("Test"), buildPath, "");
        builder.Root.Add(assetBuildResult.BuildSteps);

        var buildResult = builder.Run(Builder.Mode.Build, false);
        Assert.Equal(BuildResultCode.Successful, buildResult);

        RethrowAssertsFromThread(ex);
    }

    [Fact]
    public void TestCompileSettingsWithUrls()
    {
        var package = new Package { FullPath = new UFile(@"C:\Projects\Package.sdpkg"), Meta = { Name = "Test" } };
        // ReSharper disable once UnusedVariable - we need a package session to compile
        var packageSession = new PackageSession(package);

        var gameSettingsAsset = new GameSettingsAsset { Defaults = { new RenderingSettings() } };

        var gameSettingsAssetItem = new AssetItem("GameSettings Asset", gameSettingsAsset, package);
        var matAsset = new AssetItem("Material Asset A", new MaterialAsset(), package);

        var testConfig = new TestConfiguration
        {
            MaterialReferenced = new UrlReference<Material>(matAsset.Id, matAsset.Location)
        };
        gameSettingsAsset.Defaults.Add(testConfig);

        package.Assets.Add(matAsset);
        package.Assets.Add(gameSettingsAssetItem);
        package.RootAssets.Add(new AssetReference(gameSettingsAssetItem.Id, gameSettingsAssetItem.Location));

        // Create context
        var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };
        context.SetGameSettingsAsset(gameSettingsAsset);

        var assetBuilder = new PackageCompiler(new RootPackageAssetEnumerator(package));
        var assetBuildResult = assetBuilder.Prepare(context);
        Assert.Equal(2, assetBuildResult.BuildSteps.Count);
        var buildPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var builder = new Builder(GlobalLogger.GetLogger("Test"), buildPath, "");
        builder.Root.Add(assetBuildResult.BuildSteps);

        var buildResult = builder.Run(Builder.Mode.Build, false);
        Assert.Equal(BuildResultCode.Successful, buildResult);
    }

    [Fact(Skip = "Either non-deterministic or broken (failing 50%)")]
    public void TestRuntime()
    {
        var package = new Package();
        // ReSharper disable once UnusedVariable - we need a package session to compile
        var packageSession = new PackageSession(package);
        var otherAssets = new List<AssetItem>
        {
            new("asset11", new MyAsset11(), package),
            new("asset12", new MyAsset12(), package),
            new("asset13", new MyAsset13(), package),
        };
        otherAssets.ForEach(x => package.Assets.Add(x));

        var compileAssetReference = new MyAsset4
        {
            CompileAssetReference = CreateRef<MyContent11>(otherAssets[0]),
            CompileContentReference = CreateRef<MyContent12>(otherAssets[1]),
            CompileRuntimeReference = CreateRef<MyContent13>(otherAssets[2]),
        };
        var assetItem = new AssetItem("asset4", compileAssetReference, package);
        package.Assets.Add(assetItem);

        var asset = new MyAsset1 { CompileAssetReference = CreateRef<MyContent2>(assetItem) };
        assetItem = new AssetItem("asset1", asset, package);
        package.Assets.Add(assetItem);
        package.RootAssets.Add(new AssetReference(assetItem.Id, assetItem.Location));

        // Create context
        var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };

        // Builds the project
        Exception? ex = null;
        MyAsset1Compiler.AssertFunc = (url, ass, pkg) =>
        {
            AssertInThread(ref ex, () => Assert.Single(TestCompilerBase.CompiledAssets));
            AssertInThread(ref ex, () => Assert.Equal(compileAssetReference.Id, TestCompilerBase.CompiledAssets.First().Id));
        };

        var assetBuilder = new PackageCompiler(new RootPackageAssetEnumerator(package));
        var assetBuildResult = assetBuilder.Prepare(context);
        // Since MyAsset4 is a Runtime reference, it should be compiled, so we should have 2 asset (MyAsset1 and MyAsset4) to compile.
        Assert.Equal(2, assetBuildResult.BuildSteps.Count);
        var buildPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var builder = new Builder(GlobalLogger.GetLogger("Test"), buildPath, "");
        builder.Root.Add(assetBuildResult.BuildSteps);
        builder.Run(Builder.Mode.Build, false);
        RethrowAssertsFromThread(ex);
    }

    [Fact]
    public void AnAssetFirstNeededToCompileAnotherIsCompiledForALaterRuntimeReference()
    {
        var package = new Package();
        // ReSharper disable once UnusedVariable - we need a package session to compile
        var packageSession = new PackageSession(package);
        // As a material that is the archetype of another and is used by a model
        var shared = new AssetItem("shared", new SharedAsset(), package);
        var derived = new AssetItem("derived", new DerivedAsset { Base = CreateRef<SharedContent>(shared) }, package);
        var user = new AssetItem("user", new UserAsset { Shared = CreateRef<SharedContent>(shared) }, package);
        var root = new AssetItem("root", new TwoPathsAsset { Derived = CreateRef<DerivedContent>(derived), User = CreateRef<UserContent>(user) }, package);
        foreach (var item in new[] { shared, derived, user, root })
            package.Assets.Add(item);
        package.RootAssets.Add(new AssetReference(root.Id, root.Location));
        var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };

        // The root follows its links in an order that changes with each compiler: in about half of them, the derived asset comes
        // first and reaches the shared one, which it needs only to compile
        for (var i = 0; i < 32; i++)
        {
            var assetBuildResult = new PackageCompiler(new RootPackageAssetEnumerator(package)).Prepare(context);
            Assert.False(assetBuildResult.HasErrors);
            Assert.Contains(shared, assetBuildResult.BuildSteps.Steps.OfType<AssetBuildStep>().Select(x => x.AssetItem));
        }
    }

    private static void AssertInThread(ref Exception? ex, Action assert)
    {
        try
        {
            assert();
        }
        catch (Exception e)
        {
            ex = e;
        }
    }

    private static void RethrowAssertsFromThread(Exception? ex)
    {
        if (ex != null)
        {
            ExceptionDispatchInfo.Capture(ex).Throw();
        }
    }

    #region Types

    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent1>), Profile = "Content")]
    public class MyContent1 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent2>), Profile = "Content")]
    public class MyContent2 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent3>), Profile = "Content")]
    public class MyContent3 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent4>), Profile = "Content")]
    public class MyContent4 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent5>), Profile = "Content")]
    public class MyContent5 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent6>), Profile = "Content")]
    public class MyContent6 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent7>), Profile = "Content")]
    public class MyContent7 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent8>), Profile = "Content")]
    public class MyContent8 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent9>), Profile = "Content")]
    public class MyContent9 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent10>), Profile = "Content")]
    public class MyContent10 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent11>), Profile = "Content")]
    public class MyContent11 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent12>), Profile = "Content")]
    public class MyContent12 { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<MyContent13>), Profile = "Content")]
    public class MyContent13 { }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent1))]
    public class MyAsset1 : Asset
    {
        public MyContent2? CompileAssetReference;
        public MyContent3? CompileContentReference;
        public MyContent4? CompileRuntimeReference;
    }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent2))]
    public class MyAsset2 : Asset
    {
        public MyContent5? CompileAssetReference;
        public MyContent6? CompileContentReference;
        public MyContent7? CompileRuntimeReference;
    }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent3))]
    public class MyAsset3 : Asset
    {
        public MyContent8? CompileAssetReference;
        public MyContent9? CompileContentReference;
        public MyContent10? CompileRuntimeReference;
    }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent4))]
    public class MyAsset4 : Asset
    {
        public MyContent11? CompileAssetReference;
        public MyContent12? CompileContentReference;
        public MyContent13? CompileRuntimeReference;
    }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent5))]
    public class MyAsset5 : Asset { }
    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent6))]
    public class MyAsset6 : Asset { }
    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent7))]
    public class MyAsset7 : Asset { }
    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent8))]
    public class MyAsset8 : Asset { }
    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent9))]
    public class MyAsset9 : Asset { }
    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent10))]
    public class MyAsset10 : Asset { }
    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent11))]
    public class MyAsset11 : Asset { }
    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent12))]
    public class MyAsset12 : Asset { }
    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(MyContent13))]
    public class MyAsset13 : Asset { }

    [AssetCompiler(typeof(MyAsset1), typeof(AssetCompilationContext))]
    public class MyAsset1Compiler : TestAssertCompiler<MyAsset1>
    {
        public override IEnumerable<BuildDependencyInfo> GetInputTypes(AssetItem assetItem)
        {
            yield return new BuildDependencyInfo(typeof(MyAsset2), typeof(AssetCompilationContext), BuildDependencyType.CompileAsset);
            yield return new BuildDependencyInfo(typeof(MyAsset3), typeof(AssetCompilationContext), BuildDependencyType.CompileContent);
            yield return new BuildDependencyInfo(typeof(MyAsset4), typeof(AssetCompilationContext), BuildDependencyType.Runtime);
        }

        public static Action<string, MyAsset1, IAssetFinder>? AssertFunc;
        protected override void DoCommandAssert(string url, MyAsset1 parameters, IAssetFinder package) => AssertFunc?.Invoke(url, parameters, package);
    }

    [AssetCompiler(typeof(MyAsset2), typeof(AssetCompilationContext))]
    public class MyAsset2Compiler : TestAssertCompiler<MyAsset2> { }
    [AssetCompiler(typeof(MyAsset3), typeof(AssetCompilationContext))]
    public class MyAsset3Compiler : TestAssertCompiler<MyAsset3> { }
    [AssetCompiler(typeof(MyAsset4), typeof(AssetCompilationContext))]
    public class MyAsset4Compiler : TestAssertCompiler<MyAsset4> { }
    [AssetCompiler(typeof(MyAsset5), typeof(AssetCompilationContext))]
    public class MyAsset5Compiler : TestAssertCompiler<MyAsset5> { }
    [AssetCompiler(typeof(MyAsset6), typeof(AssetCompilationContext))]
    public class MyAsset6Compiler : TestAssertCompiler<MyAsset6> { }
    [AssetCompiler(typeof(MyAsset7), typeof(AssetCompilationContext))]
    public class MyAsset7Compiler : TestAssertCompiler<MyAsset7> { }
    [AssetCompiler(typeof(MyAsset8), typeof(AssetCompilationContext))]
    public class MyAsset8Compiler : TestAssertCompiler<MyAsset8> { }
    [AssetCompiler(typeof(MyAsset9), typeof(AssetCompilationContext))]
    public class MyAsset9Compiler : TestAssertCompiler<MyAsset9> { }
    [AssetCompiler(typeof(MyAsset10), typeof(AssetCompilationContext))]
    public class MyAsset10Compiler : TestAssertCompiler<MyAsset10> { }
    [AssetCompiler(typeof(MyAsset11), typeof(AssetCompilationContext))]
    public class MyAsset11Compiler : TestAssertCompiler<MyAsset11> { }
    [AssetCompiler(typeof(MyAsset12), typeof(AssetCompilationContext))]
    public class MyAsset12Compiler : TestAssertCompiler<MyAsset12> { }
    [AssetCompiler(typeof(MyAsset13), typeof(AssetCompilationContext))]
    public class MyAsset13Compiler : TestAssertCompiler<MyAsset13> { }

    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<SharedContent>), Profile = "Content")]
    public class SharedContent { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<DerivedContent>), Profile = "Content")]
    public class DerivedContent { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<UserContent>), Profile = "Content")]
    public class UserContent { }
    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<TwoPathsContent>), Profile = "Content")]
    public class TwoPathsContent { }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(SharedContent))]
    public class SharedAsset : Asset { }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(DerivedContent))]
    public class DerivedAsset : Asset
    {
        public SharedContent? Base;
    }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(UserContent))]
    public class UserAsset : Asset
    {
        public SharedContent? Shared;
    }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(TwoPathsContent))]
    public class TwoPathsAsset : Asset
    {
        public DerivedContent? Derived;
        public UserContent? User;
    }

    [AssetCompiler(typeof(SharedAsset), typeof(AssetCompilationContext))]
    public class SharedAssetCompiler : TestAssertCompiler<SharedAsset> { }

    // As the material compiler with the materials it references
    [AssetCompiler(typeof(DerivedAsset), typeof(AssetCompilationContext))]
    public class DerivedAssetCompiler : TestAssertCompiler<DerivedAsset>
    {
        public override IEnumerable<BuildDependencyInfo> GetInputTypes(AssetItem assetItem)
        {
            yield return new BuildDependencyInfo(typeof(SharedAsset), typeof(AssetCompilationContext), BuildDependencyType.CompileAsset);
        }
    }

    // As the procedural model compiler with its materials
    [AssetCompiler(typeof(UserAsset), typeof(AssetCompilationContext))]
    public class UserAssetCompiler : TestAssertCompiler<UserAsset>
    {
        public override IEnumerable<BuildDependencyInfo> GetInputTypes(AssetItem assetItem)
        {
            yield return new BuildDependencyInfo(typeof(SharedAsset), typeof(AssetCompilationContext), BuildDependencyType.Runtime | BuildDependencyType.CompileAsset);
        }
    }

    [AssetCompiler(typeof(TwoPathsAsset), typeof(AssetCompilationContext))]
    public class TwoPathsAssetCompiler : TestAssertCompiler<TwoPathsAsset>
    {
        public override IEnumerable<BuildDependencyInfo> GetInputTypes(AssetItem assetItem)
        {
            yield return new BuildDependencyInfo(typeof(DerivedAsset), typeof(AssetCompilationContext), BuildDependencyType.Runtime);
            yield return new BuildDependencyInfo(typeof(UserAsset), typeof(AssetCompilationContext), BuildDependencyType.Runtime);
        }
    }

    [DataContract, ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<DiffuseFeatureContent>), Profile = "Content")]
    public class DiffuseFeatureContent : IMaterialDiffuseFeature
    {
        public static Action<MaterialGeneratorContext>? AssertFunc;

        public void Visit(MaterialGeneratorContext context)
        {
            AssertFunc?.Invoke(context);
        }

        public bool Enabled { get; set; }
    }

    [DataContract, AssetDescription(".sdmytest"), AssetContentType(typeof(DiffuseFeatureContent))]
    public class DiffuseFeatureAsset : Asset { }

    [AssetCompiler(typeof(DiffuseFeatureAsset), typeof(AssetCompilationContext))]
    public class DiffuseFeatureAssetCompiler : TestAssertCompiler<DiffuseFeatureAsset> { }

    [DataContract]
    public class TestConfiguration : Data.Configuration
    {
        public UrlReference<Material> MaterialReferenced;
    }

    #endregion Types
}
