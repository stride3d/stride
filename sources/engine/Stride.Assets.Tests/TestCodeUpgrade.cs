// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Stride.Assets;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Xunit;
using static Stride.Assets.CodeUpgrades;

namespace Stride.Assets.Tests;

/// <summary>
/// In-memory tests for the symbol-driven code-upgrade engine. These validate semantic precision and
/// the rewrite shape without a real Stride package: a stub type stands in for the migrated member, and
/// an unrelated same-named member proves the rewrite never fires on the wrong symbol.
/// </summary>
public class TestCodeUpgrade
{
    private static IEnumerable<MetadataReference> FrameworkReferences()
    {
        var trustedAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty;
        foreach (var path in trustedAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                yield return MetadataReference.CreateFromFile(path);
        }
    }

    private static Task<string> ApplyAsync(string source, params CodeStep[] steps) => ApplyAsync(source, otherSource: null, DocumentationMode.Parse, steps);

    // documentationMode: the one the project is opened with; None for a project that generates no documentation file
    private static Task<string> ApplyAsync(string source, DocumentationMode documentationMode, params CodeStep[] steps) => ApplyAsync(source, otherSource: null, documentationMode, steps);

    // otherSource: a second document of the project, that the result does not show
    private static Task<string> ApplyAsync(string source, string otherSource, params CodeStep[] steps) => ApplyAsync(source, otherSource, DocumentationMode.Parse, steps);

    private static async Task<string> ApplyAsync(string source, string otherSource, DocumentationMode documentationMode, params CodeStep[] steps)
    {
        var (workspace, solution, projectId, documentId) = CreateSolution(source, documentationMode, otherSource: otherSource);
        using var _ = workspace;

        IReadOnlyList<ProjectId> targets = [projectId];
        foreach (var step in steps)
            solution = await step.Upgrade(solution, targets, CancellationToken.None);

        var document = solution.GetDocument(documentId);
        var text = await document.GetTextAsync();
        return text.ToString();
    }

    // A project of one document (and otherSource, a second one), opened as the runner opens it
    private static (AdhocWorkspace Workspace, Solution Solution, ProjectId ProjectId, DocumentId DocumentId) CreateSolution(string source, DocumentationMode documentationMode, string? filePath = null, string? otherSource = null)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var projectInfo = ProjectInfo.Create(projectId, VersionStamp.Create(), "TestProject", "TestProject", LanguageNames.CSharp)
            .WithMetadataReferences(FrameworkReferences())
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            // C# 14 extension members are the real #3037 shape; parse at the latest language version.
            .WithParseOptions(new CSharpParseOptions(LanguageVersion.Preview, documentationMode));
        workspace.AddProject(projectInfo);

        var documentId = DocumentId.CreateNewId(projectId);
        // Give the document a real path: the engine only migrates on-disk user source (it writes back by path).
        var solution = workspace.CurrentSolution.AddDocument(documentId, "Test.cs", SourceText.From(source), filePath: filePath ?? Path.Combine(Path.GetTempPath(), "Test.cs"));
        if (otherSource != null)
            solution = solution.AddDocument(DocumentId.CreateNewId(projectId), "Other.cs", SourceText.From(otherSource), filePath: Path.Combine(Path.GetTempPath(), "Other.cs"));
        // As the runner opens it
        solution = RoslynCodeUpgradeRunner.ParseDocumentationComments(solution);
        return (workspace, solution, projectId, documentId);
    }

    // No error, and every cref names something
    private static void AssertCompiles(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Diagnose));
        var compilation = CSharpCompilation.Create("Check", [syntaxTree], FrameworkReferences(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error || x.Id is "CS1574" or "CS1580" or "CS1584" or "CS0419"));
    }

    [Fact]
    public async Task PropertyToMethodWrapsOnlyTheMatchingSymbol()
    {
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public bool IsSRgb => true;
                }
                class Other
                {
                    public bool IsSRgb => false;
                }
                class Usage
                {
                    bool A(Target t) => t.IsSRgb;
                    bool B(Other o) => o.IsSRgb;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(PropertyToMethod("TestNs.Target", "IsSRgb")));

        // The matching access is wrapped in an invocation; the unrelated same-named access is untouched.
        Assert.Contains("t.IsSRgb()", result);
        Assert.Contains("o.IsSRgb;", result);
        Assert.DoesNotContain("o.IsSRgb()", result);
        Assert.DoesNotContain("t.IsSRgb;", result);
    }

    [Fact]
    public async Task MemberToExtensionQualifiesBareUsesAndImportsTheNamespace()
    {
        // A bare use needs `this.` (simple-name lookup skips extension members); a same-named member elsewhere is untouched
        var source = """
            namespace TestNs
            {
                class AudioSystem { public object Engine; }
                class Game
                {
                    public AudioSystem Audio => null;
                }
                class Other
                {
                    public AudioSystem Audio => null;
                }
                class Script : Game
                {
                    object A() => Audio.Engine;
                    object B() => this.Audio.Engine;
                    object C(Game g) => g.Audio;
                    object D(Game g) => g?.Audio;
                    object E() => base.Audio;
                    object F(Other o) => o.Audio;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MemberToExtension("TestNs.Game", "Audio", "Extensions.Audio")));

        Assert.StartsWith("using Extensions.Audio;", result);
        Assert.Equal(1, result.Split("using Extensions.Audio;").Length - 1);
        Assert.Contains("object A() => this.Audio.Engine;", result);
        Assert.Contains("object B() => this.Audio.Engine;", result);
        Assert.Contains("object C(Game g) => g.Audio;", result);
        Assert.Contains("object D(Game g) => g?.Audio;", result);
        Assert.Contains("object E() => this.Audio;", result);
        Assert.Contains("object F(Other o) => o.Audio;", result);
    }

    [Fact]
    public async Task MemberToExtensionLeavesNamesThatAreNotExpressions()
    {
        // A cref and a property pattern name the member without an expression to qualify: left alone, the rest migrates
        var source = """
            namespace TestNs
            {
                class AudioSystem { public object Engine; }
                class Game
                {
                    public AudioSystem Audio => null;
                }
                /// <summary>Plays through <see cref="Game.Audio"/>.</summary>
                class Script : Game
                {
                    bool A(Game g) => g is { Audio: not null };
                    object B() => Audio;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MemberToExtension("TestNs.Game", "Audio", "Extensions.Audio")));

        Assert.Contains("<see cref=\"Game.Audio\"/>", result);
        Assert.Contains("bool A(Game g) => g is { Audio: not null };", result);
        Assert.Contains("object B() => this.Audio;", result);
    }

    [Fact]
    public async Task MemberToExtensionImportsNothingForADocumentationReference()
    {
        var source = """
            namespace TestNs
            {
                class Game
                {
                    public object Audio => null;
                }
                /// <summary>Plays through <see cref="Game.Audio"/>.</summary>
                class Script : Game { }
            }
            """;

        var result = await ApplyAsync(source, DocumentationMode.None, Rewrite(MemberToExtension("TestNs.Game", "Audio", "Extensions.Audio")));

        Assert.Equal(source, result);
    }

    [Fact]
    public async Task MemberToExtensionRoutesUsesThroughAnotherMember()
    {
        // Every use of the old member, bare or qualified, goes through the Game property
        var source = """
            namespace TestNs
            {
                class AudioSystem { public object Engine; }
                class Game { }
                class ScriptComponent
                {
                    public Game Game => null;
                    public AudioSystem Audio => null;
                }
                class Script : ScriptComponent
                {
                    object A() => Audio.Engine;
                    object B() => this.Audio.Engine;
                    object C(ScriptComponent s) => s.Audio;
                    object D(ScriptComponent s) => s?.Audio.Engine;
                    object E() => base.Audio;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MemberToExtension("TestNs.ScriptComponent", "Audio", "Extensions.Audio", throughMember: "Game")));

        Assert.StartsWith("using Extensions.Audio;", result);
        Assert.Contains("object A() => Game.Audio.Engine;", result);
        Assert.Contains("object B() => this.Game.Audio.Engine;", result);
        Assert.Contains("object C(ScriptComponent s) => s.Game.Audio;", result);
        Assert.Contains("object D(ScriptComponent s) => s?.Game.Audio.Engine;", result);
        Assert.Contains("object E() => base.Game.Audio;", result);
    }

    [Fact]
    public async Task PropertyToMethodMigratesCSharp14ExtensionProperty()
    {
        // The actual #3037 case: an extension *property* (C# 14 extension block) turned into a method.
        // This is what PixelFormatExtensions.IsSRgb is — validates the member resolver walks the
        // nested extension grouping type and FindReferences binds the instance-sugar usage.
        var source = """
            namespace TestNs
            {
                enum MyFormat { A, B }
                static class MyFormatExtensions
                {
                    extension(MyFormat format)
                    {
                        public bool IsSRgb => format == MyFormat.A;
                    }
                }
                class Usage
                {
                    bool A(MyFormat f) => f.IsSRgb;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(PropertyToMethod("TestNs.MyFormatExtensions", "IsSRgb")));

        Assert.Contains("f.IsSRgb()", result);
        Assert.DoesNotContain("=> f.IsSRgb;", result);
    }

    [Fact]
    public async Task PropertyToMethodHandlesConditionalAccess()
    {
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public bool IsSRgb => true;
                }
                class Usage
                {
                    bool? A(Target t) => t?.IsSRgb;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(PropertyToMethod("TestNs.Target", "IsSRgb")));

        Assert.Contains("t?.IsSRgb()", result);
    }

    [Fact]
    public async Task PropertyToMethodIsIdempotent()
    {
        // A property already migrated to a method call must not be double-wrapped on a re-run.
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public bool IsSRgb() => true;
                }
                class Usage
                {
                    bool A(Target t) => t.IsSRgb();
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(PropertyToMethod("TestNs.Target", "IsSRgb")));

        Assert.Contains("t.IsSRgb()", result);
        Assert.DoesNotContain("t.IsSRgb()()", result);
    }

    [Fact]
    public async Task MethodToPropertyUnwrapsOnlyTheMatchingSymbol()
    {
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public bool IsSRgb() => true;
                }
                class Other
                {
                    public bool IsSRgb() => false;
                }
                class Usage
                {
                    bool A(Target t) => t.IsSRgb();
                    bool B(Other o) => o.IsSRgb();
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MethodToProperty("TestNs.Target", "IsSRgb")));

        // The matching call loses its parentheses; the unrelated same-named call is untouched.
        Assert.Contains("=> t.IsSRgb;", result);
        Assert.Contains("o.IsSRgb();", result);
        Assert.DoesNotContain("t.IsSRgb()", result);
        Assert.DoesNotContain("o.IsSRgb;", result);
    }

    [Fact]
    public async Task MethodToPropertyMigratesExtensionMethod()
    {
        // The actual #3037 case: a classic extension *method* (the 4.1 form) became a property — so
        // f.IsSRgb() -> f.IsSRgb. Validates the member resolver finds the static extension method and
        // FindReferences binds the instance-sugar call.
        var source = """
            namespace TestNs
            {
                enum MyFormat { A, B }
                static class MyFormatExtensions
                {
                    public static bool IsSRgb(this MyFormat format) => format == MyFormat.A;
                }
                class Usage
                {
                    bool A(MyFormat f) => f.IsSRgb();
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MethodToProperty("TestNs.MyFormatExtensions", "IsSRgb")));

        Assert.Contains("=> f.IsSRgb;", result);
        Assert.DoesNotContain("f.IsSRgb()", result);
    }

    [Fact]
    public async Task MethodToPropertyHandlesConditionalAccess()
    {
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public bool IsSRgb() => true;
                }
                class Usage
                {
                    bool? A(Target t) => t?.IsSRgb();
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MethodToProperty("TestNs.Target", "IsSRgb")));

        Assert.Contains("t?.IsSRgb;", result);
        Assert.DoesNotContain("t?.IsSRgb()", result);
    }

    [Fact]
    public async Task ParameterRenameRenamesNamedArgumentOnConstructor()
    {
        // The actual #3249 case: IndexBufferBinding's constructor parameter `count` became `indexCount`,
        // breaking call sites that used a named argument.
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public Target(int count, int offset = 0) { }
                }
                class Other
                {
                    public Other(int count) { }
                }
                class Usage
                {
                    Target A() => new Target(count: 5);
                    Target B() => new(count: 5);
                    Target C(int count) => new Target(count);
                    Other D() => new Other(count: 5);
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(ParameterRename("TestNs.Target", ".ctor", "count", "indexCount")));

        // Named arguments on the matching constructor are renamed (explicit and implicit creation)...
        Assert.Contains("new Target(indexCount: 5)", result);
        Assert.Contains("new(indexCount: 5)", result);
        // ...while positional arguments and the unrelated same-shaped constructor are untouched.
        Assert.Contains("new Target(count);", result);
        Assert.Contains("new Other(count: 5)", result);
    }

    [Fact]
    public async Task ParameterRenameRenamesNamedArgumentOnMethod()
    {
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public void Fill(int count) { }
                    public void Fill(string other) { }
                }
                class Usage
                {
                    void A(Target t) => t.Fill(count: 3);
                    void B(Target t) => t.Fill(other: "x");
                    void C(Target t) => t?.Fill(count: 3);
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(ParameterRename("TestNs.Target", "Fill", "count", "newCount")));

        Assert.Contains("t.Fill(newCount: 3)", result);
        Assert.Contains("t?.Fill(newCount: 3)", result);
        // The overload without the renamed parameter is untouched.
        Assert.Contains("t.Fill(other: \"x\")", result);
    }

    [Fact]
    public async Task ArgumentRemoveDropsThePositionalOrNamedArgumentOfAMethod()
    {
        // The 4.6.3 shape: BufferPool.New lost its allocator, which it ignored.
        var source = """
            namespace TestNs
            {
                class Allocator { }
                class Device { }
                class Pool
                {
                    public static Pool New(Allocator allocator, Device device, int size) => new();
                    public static Pool New(Device device) => new();
                }
                class Other
                {
                    public static Other New(Allocator allocator, Device device, int size) => new();
                }
                class Usage
                {
                    Pool A(Allocator a, Device d) => Pool.New(a, d, 1024);
                    Pool B(Allocator a, Device d) => Pool.New(device: d, size: 1024, allocator: a);
                    Pool C(Device d) => Pool.New(d);
                    Other D(Allocator a, Device d) => Other.New(a, d, 1024);
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(ArgumentRemove("TestNs.Pool", "New", "allocator")));

        Assert.Contains("Pool.New(d, 1024)", result);
        Assert.Contains("Pool.New(device: d, size: 1024)", result);
        // The overload without the parameter and the unrelated same-shaped method are untouched.
        Assert.Contains("Pool.New(d);", result);
        Assert.Contains("Other.New(a, d, 1024)", result);
    }

    // The 4.6.3 shape: the blocking reads of Buffer and Texture became ReadBack and Wait. The stubs have both, so that a
    // result compiles.
    private const string ReadBackSource = """
        namespace TestNs
        {
            using System;
            using System.IO;

            public class CommandList { }
            public enum ImageFileType { Png }
            public enum TexturePlane { Depth, Stencil }
            public struct Vector { public float X; }
            public class Image : IDisposable { public void Save(Stream imageStream, ImageFileType fileType) { } public void Dispose() { } }
            public readonly struct PendingReadback<T> { public int Length => 0; public bool IsCompleted => true; public bool TryGetData(Span<T> destination) => true; public T[] Wait() => null; public void Wait(Span<T> destination) { } }
            public readonly struct PendingImageReadback { public bool IsCompleted => true; public Image Wait() => null; }
            public class Buffer
            {
                public T[] GetData<T>(CommandList commandList) where T : unmanaged => null;
                public void GetData<T>(CommandList commandList, T[] toData) where T : unmanaged { }
                public void GetData<T>(CommandList commandList, Span<T> toData) where T : unmanaged { }
                public void GetData<T>(CommandList commandList, ref T toData) where T : unmanaged { }
                public void GetData<T>(CommandList commandList, Buffer stagingBuffer, T[] toData) where T : unmanaged { }
                public PendingReadback<T> ReadBack<T>(CommandList commandList) where T : unmanaged => default;
                public PendingReadback<T> ReadBack<T>(CommandList commandList, int offset, int count) where T : unmanaged => default;
            }
            public class Buffer<T> : Buffer where T : unmanaged
            {
                public T[] GetData(CommandList commandList) => null;
            }
            public partial class Texture
            {
                public PendingReadback<T> ReadBack<T>(CommandList commandList, int arrayIndex = 0, int mipLevel = 0, TexturePlane? plane = null) where T : unmanaged => default;
                public PendingImageReadback ReadBackImage(CommandList commandList) => default;
            }
        }

        """;

    private static readonly CodeStep ReadBackUpgrade = Rewrite("Read back",
        GetDataToReadBack("TestNs.Buffer", withRange: true),
        GetDataToReadBack("TestNs.Buffer`1"),
        GetDataToReadBack("TestNs.Texture"),
        ImageReadsToReadBackImage("TestNs.Texture"));

    [Fact]
    public async Task GetDataToReadBackMovesTheBlockingReadsOfMaster()
    {
        var source = ReadBackSource + """
            namespace TestNs
            {
                using System.IO;

                public partial class Texture
                {
                    public T[] GetData<T>(CommandList commandList, int arrayIndex = 0, int mipLevel = 0) where T : unmanaged => null;
                    public bool GetData<T>(CommandList commandList, T[] toData, int arrayIndex = 0, int mipLevel = 0, bool doNotWait = false) where T : unmanaged => true;
                    public bool GetData<T>(CommandList commandList, Texture stagingTexture, T[] toData, int arrayIndex = 0, int mipLevel = 0, bool doNotWait = false) where T : unmanaged => true;
                    public Image GetDataAsImage(CommandList commandList) => null;
                    public Image GetDataAsImage(CommandList commandList, Texture stagingTexture) => null;
                    public void Save(CommandList commandList, Stream stream, ImageFileType fileType) { }
                    public void Save(CommandList commandList, Stream stream, Texture stagingTexture, ImageFileType fileType) { }
                }
            }

            namespace UserNs
            {
                using System.IO;
                using TestNs;

                class Holder { public int[] Data; }

                class Usage
                {
                    int[] A(Buffer b, CommandList c) => b.GetData<int>(c);
                    void B(Buffer b, CommandList c, int[] data) => b.GetData(c, data);
                    void C(Buffer b, CommandList c, Holder h) { b.GetData(c, h.Data); }
                    void E(Buffer b, CommandList c, ref Vector v) { b.GetData(c, ref v); }
                    void F(Buffer b, CommandList c, int[] data) => b.GetData(toData: data, commandList: c);
                    int[] G(Buffer<int> b, CommandList c) => b?.GetData(c);
                    float[] H(Texture t, CommandList c) => t.GetData<float>(c, 1, mipLevel: 2);
                    void I(Texture t, CommandList c, float[] d) { t.GetData(c, d, 1, 2, false); }
                    void J(Texture t, CommandList c, float[] d) => t.GetData(c, mipLevel: 1, toData: d, doNotWait: false);
                    Image K(Texture t, CommandList c) => t.GetDataAsImage(c);
                    void L(Texture t, CommandList c, Stream s) { t.Save(c, s, ImageFileType.Png); }
                    void M(Texture t, CommandList c, Stream s, object image) { t.Save(fileType: ImageFileType.Png, stream: s, commandList: c); }
                    T[] N<T>(Buffer b, CommandList c) where T : unmanaged => b.GetData<T>(c);
                    void O(Texture t, Buffer<float> o, CommandList c) => t.GetData(c, o.GetData(c));
                    void P(Buffer b, CommandList c, int[] data)
                    {
                        // Read the counts
                        b.GetData(c, data); // all of them
                    }
                    void Q(Texture t, CommandList c, float[] d)
                    {
                        t.GetData(c,
                            d,
                            1);
                    }

                    // Left as they are
                    bool R(Texture t, CommandList c, float[] d) => t.GetData(c, d);
                    void S(Texture t, CommandList c, float[] d) { t.GetData(c, d, doNotWait: true); }
                    void T2(Texture t, CommandList c, float[] d, bool w) { t.GetData(c, d, 0, 0, w); }
                    void U(Texture t, Texture staging, CommandList c, float[] d) { t.GetData(c, staging, d); }
                    Image V(Texture t, Texture staging, CommandList c) => t.GetDataAsImage(c, staging);
                    void W(Buffer b, Buffer staging, CommandList c, int[] d) { b.GetData(c, staging, d); }
                    System.Func<CommandList, int[]> X(Buffer<int> b) => b.GetData;
                    void Y(Texture t, CommandList c, Stream s) => t.Save(c, s, ImageFileType.Png);
                    void Z(Buffer<Vector> b, CommandList c, ref Vector v) { b?.GetData(c, ref v); }
                    void D(Buffer b, CommandList c) => b.GetData(c, new int[4]);
                    void E2(Buffer b, CommandList c, Vector[] v) => b.GetData(c, ref v[0]);
                    void E3(Buffer b, Buffer<int> o, CommandList c) => b.GetData(c, o.GetData(c));
                }
            }
            """;

        var result = await ApplyAsync(source, ReadBackUpgrade);

        Assert.Contains("int[] A(Buffer b, CommandList c) => b.ReadBack<int>(c).Wait();", result);
        // A Buffer read as many elements as the destination holds
        Assert.Contains("void B(Buffer b, CommandList c, int[] data) => b.ReadBack<int>(c, 0, data.Length).Wait(data);", result);
        Assert.Contains("{ b.ReadBack<int>(c, 0, h.Data.Length).Wait(h.Data); }", result);
        Assert.Contains("{ v = b.ReadBack<Vector>(c, 0, 1).Wait()[0]; }", result);
        Assert.Contains("void F(Buffer b, CommandList c, int[] data) => b.ReadBack<int>(commandList: c, 0, data.Length).Wait(data);", result);
        Assert.Contains("int[] G(Buffer<int> b, CommandList c) => b?.ReadBack<int>(c).Wait();", result);
        Assert.Contains("float[] H(Texture t, CommandList c) => t.ReadBack<float>(c, 1, mipLevel: 2).Wait();", result);
        // doNotWait: false goes
        Assert.Contains("{ t.ReadBack<float>(c, 1, 2).Wait(d); }", result);
        Assert.Contains("void J(Texture t, CommandList c, float[] d) => t.ReadBack<float>(c, mipLevel: 1).Wait(d);", result);
        Assert.Contains("Image K(Texture t, CommandList c) => t.ReadBackImage(c).Wait();", result);
        // Save disposed its image
        Assert.Contains("{ using (var image = t.ReadBackImage(c).Wait()) image.Save(s, ImageFileType.Png); }", result);
        Assert.Contains("{ using (var image1 = t.ReadBackImage(commandList: c).Wait()) image1.Save(s, ImageFileType.Png); }", result);
        Assert.Contains("T[] N<T>(Buffer b, CommandList c) where T : unmanaged => b.ReadBack<T>(c).Wait();", result);
        Assert.Contains("void O(Texture t, Buffer<float> o, CommandList c) => t.ReadBack<float>(c).Wait(o.ReadBack<float>(c).Wait());", result);
        Assert.Contains("""
                        // Read the counts
                        b.ReadBack<int>(c, 0, data.Length).Wait(data); // all of them
            """, result);
        Assert.Contains("""
                        t.ReadBack<float>(c,
                            1).Wait(d);
            """, result);

        // A used result, another doNotWait, a staging resource, a method group, a Save that is no statement, a ref through ?.,
        // a Buffer destination that the count would evaluate twice, and a ref that is no statement
        Assert.Contains("bool R(Texture t, CommandList c, float[] d) => t.GetData(c, d);", result);
        Assert.Contains("{ t.GetData(c, d, doNotWait: true); }", result);
        Assert.Contains("{ t.GetData(c, d, 0, 0, w); }", result);
        Assert.Contains("{ t.GetData(c, staging, d); }", result);
        Assert.Contains("=> t.GetDataAsImage(c, staging);", result);
        Assert.Contains("{ b.GetData(c, staging, d); }", result);
        Assert.Contains("System.Func<CommandList, int[]> X(Buffer<int> b) => b.GetData;", result);
        Assert.Contains("void Y(Texture t, CommandList c, Stream s) => t.Save(c, s, ImageFileType.Png);", result);
        Assert.Contains("{ b?.GetData(c, ref v); }", result);
        Assert.Contains("void D(Buffer b, CommandList c) => b.GetData(c, new int[4]);", result);
        Assert.Contains("void E2(Buffer b, CommandList c, Vector[] v) => b.GetData(c, ref v[0]);", result);
        Assert.Contains("void E3(Buffer b, Buffer<int> o, CommandList c) => b.GetData(c, o.ReadBack<int>(c).Wait());", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task GetDataToReadBackMovesTheBlockingReadsOfThePlanes()
    {
        // The shape before the reads went: GetData of a Texture took a plane and a span, and returned nothing
        var source = ReadBackSource + """
            namespace TestNs
            {
                using System;

                public partial class Texture
                {
                    public T[] GetData<T>(CommandList commandList, int arrayIndex = 0, int mipLevel = 0, TexturePlane? plane = null) where T : unmanaged => null;
                    public void GetData<T>(CommandList commandList, T[] toData, int arrayIndex = 0, int mipLevel = 0, TexturePlane? plane = null) where T : unmanaged { }
                    public void GetData<T>(CommandList commandList, Span<T> toData, int arrayIndex = 0, int mipLevel = 0, TexturePlane? plane = null) where T : unmanaged { }
                }
            }

            namespace UserNs
            {
                using TestNs;

                class Usage
                {
                    float[] A(Texture t, CommandList c) => t.GetData<float>(c, plane: TexturePlane.Depth);
                    void B(Texture t, CommandList c, float[] d) => t.GetData(c, new System.Span<float>(d), 1, 2, TexturePlane.Stencil);
                    void C(Buffer b, CommandList c, System.Span<int> span) => b.GetData(c, span);
                }
            }
            """;

        var result = await ApplyAsync(source, ReadBackUpgrade);

        Assert.Contains("float[] A(Texture t, CommandList c) => t.ReadBack<float>(c, plane: TexturePlane.Depth).Wait();", result);
        Assert.Contains("void B(Texture t, CommandList c, float[] d) => t.ReadBack<float>(c, 1, 2, TexturePlane.Stencil).Wait(new System.Span<float>(d));", result);
        Assert.Contains("void C(Buffer b, CommandList c, System.Span<int> span) => b.ReadBack<int>(c, 0, span.Length).Wait(span);", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task ImageReadbackLosesItsBlockingMembers()
    {
        // The 4.6.3 shape: ImageReadback no longer blocks, IsResultAvailable became IsReady
        var source = """
            namespace TestNs
            {
                public class ImageReadback<T>
                {
                    public bool IsResultAvailable { get; }
                    public bool IsReady => true;
                    public bool ForceGetLatestBlocking { get; set; }
                    public T[] Result => null;
                }
            }

            namespace UserNs
            {
                using TestNs;

                class Usage
                {
                    bool A(ImageReadback<float> r) => r.IsResultAvailable;
                    void B(ImageReadback<float> r) { r.ForceGetLatestBlocking = true; }
                    ImageReadback<float> C() => new ImageReadback<float> { ForceGetLatestBlocking = true };
                    float[] D(ImageReadback<float> r) => r.Result;
                    bool E(ImageReadback<float> r) => r.ForceGetLatestBlocking;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite("ImageReadback",
            MemberRename("TestNs.ImageReadback`1", "IsResultAvailable", "IsReady"),
            AssignmentRemove("TestNs.ImageReadback`1", "ForceGetLatestBlocking")));

        Assert.Contains("bool A(ImageReadback<float> r) => r.IsReady;", result);
        Assert.DoesNotContain("ForceGetLatestBlocking = true", result);
        Assert.Contains("float[] D(ImageReadback<float> r) => r.Result;", result);
        // A read stays, for the compile error
        Assert.Contains("bool E(ImageReadback<float> r) => r.ForceGetLatestBlocking;", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task ArgumentRemoveDropsTheArgumentOfAConstructor()
    {
        // The 4.6.3 shape: the ResourceGroupAllocator constructor lost its allocator.
        var source = """
            namespace TestNs
            {
                class Allocator { }
                class CommandList { }
                class Target
                {
                    public Target(Allocator allocator, CommandList commandList) { }
                }
                class Derived : Target
                {
                    public Derived(Allocator a, CommandList c) : base(a, c) { }
                }
                class Usage
                {
                    Target A(Allocator a, CommandList c) => new Target(a, c);
                    Target B(Allocator a, CommandList c) => new(a, c);
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(ArgumentRemove("TestNs.Target", ".ctor", "allocator")));

        Assert.Contains("new Target(c)", result);
        Assert.Contains("new(c)", result);
        Assert.Contains(": base(c)", result);
    }

    [Theory]
    [InlineData(DocumentationMode.Parse)]
    [InlineData(DocumentationMode.None)]
    public async Task RemoveUnusedUsingsRemovesOnlyListedAndUnusedDirectives(DocumentationMode documentationMode)
    {
        // Namespaces are declared so they resolve, standing in for the from-version closure (where e.g.
        // SharpDX still exists). Only the unused directive matching the dropped list may be removed.
        var source = """
            using DroppedNs;
            using DroppedNs.Sub;
            using DroppedNs.Documented;
            using System.Text;

            namespace DroppedNs { public class A { } }
            namespace DroppedNs.Sub { public class B { } }
            namespace DroppedNs.Documented { public class C { } }
            namespace TestNs
            {
                /// <summary>Documented with <see cref="C"/>.</summary>
                class Usage
                {
                    A a; // keeps `using DroppedNs;` in use
                }
            }
            """;

        var result = await ApplyAsync(source, documentationMode, RemoveUnusedUsings("DroppedNs"));

        // The unused directive of the dropped namespace family is removed (sub-namespaces included)...
        Assert.DoesNotContain("using DroppedNs.Sub;", result);
        // ...the used ones stay (that code needs manual porting; removing the using would only obscure it), a cref is a use,
        Assert.Contains("using DroppedNs;", result);
        Assert.Contains("using DroppedNs.Documented;", result);
        // ...and unused directives outside the dropped list are none of our business.
        Assert.Contains("using System.Text;", result);
    }

    [Fact]
    public async Task MethodToPropertyLeavesArgumentCallsAlone()
    {
        // A call that passes arguments can't become a property access; it must be left untouched.
        var source = """
            namespace TestNs
            {
                static class MyExtensions
                {
                    public static bool IsSRgb(this int value) => value > 0;
                    public static bool IsSRgb(this int value, int extra) => value > extra;
                }
                class Usage
                {
                    bool A(int v) => v.IsSRgb(2);
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MethodToProperty("TestNs.MyExtensions", "IsSRgb")));

        Assert.Contains("v.IsSRgb(2)", result);
    }

    // The #1715 shape: memory helpers left Utilities for MemoryUtilities (same namespace), some renamed.
    private const string MovedMembersSource = """
        namespace TestNs
        {
            static class Old
            {
                public static nint AllocateMemory(int sizeInBytes, int align = 16) => 0;
                public static void FreeMemory(nint buffer) { }
                public static void Swap<T>(ref T left, ref T right) { }
                public static void Dispose(object o) { }
            }
            static class Other
            {
                public static void FreeMemory(nint buffer) { }
            }
        }
        """;

    private static readonly CodeStep MoveUpgrade = Rewrite(
        StaticMemberMove("TestNs.Old", "AllocateMemory", "TestNs.New", "Allocate"),
        StaticMemberMove("TestNs.Old", "FreeMemory", "TestNs.New", "Free"),
        StaticMemberMove("TestNs.Old", "Swap", "TestNs.New"),
        ParameterRename("TestNs.Old", "AllocateMemory", "align", "alignment"));

    [Fact]
    public async Task StaticMemberMoveRetargetsOnlyTheMatchingSymbol()
    {
        var source = MovedMembersSource + """

            namespace TestNs
            {
                class Usage
                {
                    void A(nint p) => Old.FreeMemory(p);
                    void B(nint p) => Other.FreeMemory(p);
                    void C(object o) => Old.Dispose(o);
                    void D(nint p) => TestNs.Old.FreeMemory(p);
                    void E(nint p) => global::TestNs.Old.FreeMemory(p);
                    System.Action<nint> F() => Old.FreeMemory;
                    string G() => nameof(Old.FreeMemory);
                    void H(ref int a, ref int b) => Old.Swap<int>(ref a, ref b);
                }
            }
            """;

        var result = await ApplyAsync(source, MoveUpgrade);

        Assert.Contains("=> New.Free(p);", result);
        // The qualified receiver keeps its shape.
        Assert.Contains("=> TestNs.New.Free(p);", result);
        Assert.Contains("=> global::TestNs.New.Free(p);", result);
        // Method groups, nameof and generic names are references too.
        Assert.Contains("=> New.Free;", result);
        Assert.Contains("nameof(New.Free)", result);
        Assert.Contains("New.Swap<int>(ref a, ref b)", result);
        // The unrelated same-named member and the members that stayed are untouched.
        Assert.Contains("Other.FreeMemory(p)", result);
        Assert.Contains("Old.Dispose(o)", result);
    }

    [Fact]
    public async Task StaticMemberMoveComposesWithParameterRename()
    {
        // Both rewrites hit the same reference (the method name) but edit disjoint nodes.
        var source = MovedMembersSource + """

            namespace TestNs
            {
                class Usage
                {
                    nint A() => Old.AllocateMemory(64, align: 32);
                }
            }
            """;

        var result = await ApplyAsync(source, MoveUpgrade);

        Assert.Contains("New.Allocate(64, alignment: 32)", result);
    }

    [Fact]
    public async Task StaticMemberMoveQualifiesAliasAndUsingStaticReferences()
    {
        // Neither form names the old type at the call site, so the new type can't be assumed in scope.
        var source = """
            using static TestNs.Old;
            using Alias = TestNs.Old;

            """ + MovedMembersSource + """

            namespace UserNs
            {
                class Usage
                {
                    void A(nint p) => FreeMemory(p);
                    void B(nint p) => Alias.FreeMemory(p);
                }
            }
            """;

        var result = await ApplyAsync(source, MoveUpgrade);

        Assert.Contains("void A(nint p) => TestNs.New.Free(p);", result);
        Assert.Contains("void B(nint p) => TestNs.New.Free(p);", result);
    }

    [Fact]
    public async Task StaticMemberMoveRetargetsDocumentationReferences()
    {
        // A cref is qualified as code is, and keeps its parameters
        var source = """
            using static TestNs.Old;
            using Alias = TestNs.Old;

            """ + MovedMembersSource + """

            namespace TestNs
            {
                static class New { public static void Free(nint buffer) { } }

                /// <summary>Frees with <see cref="Old.FreeMemory"/> or <see cref="TestNs.Old.FreeMemory(nint)"/>.</summary>
                class Usage { }
            }
            namespace UserNs
            {
                /// <summary>Frees with <see cref="FreeMemory"/> or <see cref="Alias.FreeMemory"/>, not <see cref="TestNs.Other.FreeMemory"/>.</summary>
                class Usage { }
            }
            """;

        var result = await ApplyAsync(source, DocumentationMode.None, MoveUpgrade);

        Assert.Contains("""/// <summary>Frees with <see cref="New.Free"/> or <see cref="TestNs.New.Free(nint)"/>.</summary>""", result);
        Assert.Contains("""/// <summary>Frees with <see cref="TestNs.New.Free"/> or <see cref="TestNs.New.Free"/>, not <see cref="TestNs.Other.FreeMemory"/>.</summary>""", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task MemberRenameRenamesOnlyTheMatchingMember()
    {
        // The 4.5.1 shape: CommandList.UnsetRenderTargets became ResetTargets.
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public void UnsetRenderTargets() { }
                    public void ResetTargets() { }
                }
                class Other
                {
                    public void UnsetRenderTargets() { }
                }
                class Usage
                {
                    void A(Target t)
                    {
                        t.UnsetRenderTargets();
                        t?.UnsetRenderTargets();
                        System.Action action = t.UnsetRenderTargets;
                    }
                    void B(Other o) => o.UnsetRenderTargets();
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MemberRename("TestNs.Target", "UnsetRenderTargets", "ResetTargets")));

        Assert.Contains("t.ResetTargets();", result);
        Assert.Contains("t?.ResetTargets();", result);
        Assert.Contains("System.Action action = t.ResetTargets;", result);
        // The unrelated same-named method is untouched.
        Assert.Contains("o.UnsetRenderTargets()", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task MemberRenameRenamesAnEnumValue()
    {
        // The 4.5.10 shape: VRApi.Oculus became VRApi.OpenXR.
        var source = """
            namespace TestNs
            {
                enum VRApi { Oculus = 0, OpenVR = 1, OpenXR = 3 }
                enum Other { Oculus }
                class Usage
                {
                    VRApi A() => VRApi.Oculus;
                    bool B(VRApi api) => api is VRApi.Oculus;
                    int C(VRApi api) { switch (api) { case VRApi.Oculus: return 1; default: return 0; } }
                    Other D() => Other.Oculus;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(MemberRename("TestNs.VRApi", "Oculus", "OpenXR")));

        Assert.Contains("VRApi A() => VRApi.OpenXR;", result);
        Assert.Contains("api is VRApi.OpenXR;", result);
        Assert.Contains("case VRApi.OpenXR:", result);
        Assert.Contains("Other D() => Other.Oculus;", result);
    }

    private const string RenamedTypeSource = """
        namespace Old.Compositing
        {
            public class VRRendererSettings { public bool Enabled; }
            public class Other { }
        }
        namespace New.VirtualReality
        {
            public class VRHeadsetProvider { public bool Enabled; }
        }
        """;

    [Fact]
    public async Task TypeRenameRenamesSimpleReferencesAndImportsTheNamespace()
    {
        var source = """
            using Old.Compositing;

            """ + RenamedTypeSource + """

            namespace UserNs
            {
                class Mine : VRRendererSettings { }
                class Usage
                {
                    VRRendererSettings A() => new VRRendererSettings { Enabled = true };
                    string B() => nameof(VRRendererSettings);
                    Other C() => null;
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(TypeRename("Old.Compositing.VRRendererSettings", "New.VirtualReality.VRHeadsetProvider")));

        Assert.Equal(1, result.Split("using New.VirtualReality;").Length - 1);
        Assert.Contains("class Mine : VRHeadsetProvider { }", result);
        Assert.Contains("VRHeadsetProvider A() => new VRHeadsetProvider { Enabled = true };", result);
        Assert.Contains("nameof(VRHeadsetProvider)", result);
        // The other types of the old namespace stay, and so does its using
        Assert.Contains("Other C() => null;", result);
        Assert.Contains("using Old.Compositing;", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task TypeRenameGivesQualifiedReferencesTheNewFullName()
    {
        var source = """
            using Alias = Old.Compositing.VRRendererSettings;

            """ + RenamedTypeSource + """

            namespace UserNs
            {
                /// <summary>Uses <see cref="Old.Compositing.VRRendererSettings"/>.</summary>
                class Usage
                {
                    Old.Compositing.VRRendererSettings A() => new global::Old.Compositing.VRRendererSettings();
                    Alias B() => new Alias();
                    string C() => nameof(Old.Compositing.VRRendererSettings);
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(TypeRename("Old.Compositing.VRRendererSettings", "New.VirtualReality.VRHeadsetProvider")));

        Assert.Contains("using Alias = New.VirtualReality.VRHeadsetProvider;", result);
        Assert.Contains("New.VirtualReality.VRHeadsetProvider A() => new global::New.VirtualReality.VRHeadsetProvider();", result);
        Assert.Contains("Alias B() => new Alias();", result);
        Assert.Contains("nameof(New.VirtualReality.VRHeadsetProvider)", result);
        Assert.Contains("""<see cref="New.VirtualReality.VRHeadsetProvider"/>""", result);
        // Nothing to import: every reference is qualified
        Assert.DoesNotContain("using New.VirtualReality;", result);
        AssertCompiles(result);
    }

    // The runner's fold: a step that throws is reported failed and changes nothing, and the steps after it still run
    [Fact]
    public async Task TheFoldReportsWhatEachStepDid()
    {
        var source = """
            namespace TestNs
            {
                class Target { public void Old() { } }
                class Usage { void A(Target t) => t.Old(); }
            }
            """;
        var (workspace, solution, projectId, documentId) = CreateSolution(source, DocumentationMode.Parse);
        using var _ = workspace;
        List<(CodeStep Step, string Id)> steps =
        [
            (Rewrite(MemberRename("TestNs.Target", "Old", "New")), "My-1.0.0-C1"),
            (Custom("Throws", (input, targets, cancellationToken) => throw new InvalidOperationException("The step throws")), "My-1.0.0-C2"),
            (Custom("Changes nothing", (input, targets, cancellationToken) => Task.FromResult(input)), "My-1.0.0-C3"),
        ];
        var report = new UpgraderReport("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), steps.Select(x => new UpgradeStepInfo(x.Id, x.Step.Title, null)));
        var log = new LoggerResult();

        solution = await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, report, "Test.csproj", log, CancellationToken.None);

        Assert.Equal([UpgradeStepStatus.Done, UpgradeStepStatus.Failed, UpgradeStepStatus.Done], report.Steps.Select(x => x.Status));
        Assert.Equal([1, 0, 0], report.Steps.Select(x => x.ChangedFiles.Count));
        Assert.Equal([1, 0, 0], report.Steps.Select(x => x.Edits));
        Assert.Equal("The step throws", report.Steps[1].Error);
        Assert.IsType<InvalidOperationException>(report.Steps[1].Exception);
        Assert.Contains(log.Messages, x => x.Type == LogMessageType.Warning && x.Text.StartsWith("My-1.0.0-C2: ", StringComparison.Ordinal));
        Assert.Contains("t.New()", (await solution.GetDocument(documentId).GetTextAsync()).ToString());
    }

    // A change a step makes on the code as the user wrote it, but not in the fold, is reported; a document a step can't change
    // stays as it was before that step, also for the steps after it
    [Fact]
    public async Task TheFoldReportsTheChangesNotMadeAndFreezesADocumentAStepCantChange()
    {
        var source = """
            namespace TestNs
            {
                class Target { public void Old() { } }
                class Usage { void A(Target t) => t.Old(); }
            }
            """;
        var (workspace, solution, projectId, documentId) = CreateSolution(source, DocumentationMode.Parse);
        using var _ = workspace;
        List<(CodeStep Step, string Id)> steps =
        [
            (Rewrite(MemberRename("TestNs.Target", "Old", "New")), "My-1.0.0-C1"),
            // Its match is the call the first step renamed: it no longer binds
            (Rewrite(MemberRename("TestNs.Target", "Old", "Other")), "My-1.0.0-C2"),
            (Custom("Fails on the document", async (input, targets, cancellationToken) =>
            {
                CodeUpgradeUnits.Failed(documentId, new InvalidOperationException("The document can't be changed"));
                return input.WithDocumentText(documentId, SourceText.From((await input.GetDocument(documentId)!.GetTextAsync(cancellationToken)) + "// Three"));
            }), "My-1.0.0-C3"),
            (Custom("Changes the document", async (input, targets, cancellationToken)
                => input.WithDocumentText(documentId, SourceText.From((await input.GetDocument(documentId)!.GetTextAsync(cancellationToken)) + "// Four"))), "My-1.0.0-C4"),
        ];
        var report = new UpgraderReport("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), steps.Select(x => new UpgradeStepInfo(x.Id, x.Step.Title, null)));

        solution = await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, report, "Test.csproj", new LoggerResult(), CancellationToken.None);

        Assert.Equal([UpgradeStepStatus.Done, UpgradeStepStatus.Partial, UpgradeStepStatus.Partial, UpgradeStepStatus.Done], report.Steps.Select(x => x.Status));
        var missed = Assert.Single(report.Steps[1].MissedChanges);
        Assert.Equal((4, "Old → Other"), (missed.Line, missed.Change));
        Assert.Equal("The document can't be changed", Assert.Single(report.Steps[2].FailedUnits).Exception?.Message);
        Assert.Empty(report.Steps[3].ChangedFiles);
        var text = (await solution.GetDocument(documentId)!.GetTextAsync()).ToString();
        Assert.Contains("t.New()", text);
        Assert.DoesNotContain("//", text);
    }

    // The place of a change not made is in the code the upgrade writes, after the lines the steps before and after it added
    [Fact]
    public async Task AChangeNotMadeIsPlacedInTheUpgradedCode()
    {
        var source = """
            namespace TestNs
            {
                class Target { public void Old() { } }
                class Usage { void A(Target t) => t.Old(); }
            }
            """;
        var (workspace, solution, projectId, documentId) = CreateSolution(source, DocumentationMode.Parse);
        using var _ = workspace;
        List<(CodeStep Step, string Id)> steps =
        [
            (Custom("Adds a line", async (input, targets, cancellationToken)
                => input.WithDocumentText(documentId, SourceText.From("// One\n" + await input.GetDocument(documentId)!.GetTextAsync(cancellationToken)))), "My-1.0.0-C1"),
            (Rewrite(MemberRename("TestNs.Target", "Old", "New")), "My-1.0.0-C2"),
            // Its match is the call the step before renamed: it no longer binds
            (Rewrite(MemberRename("TestNs.Target", "Old", "Other")), "My-1.0.0-C3"),
            (Custom("Adds another line", async (input, targets, cancellationToken)
                => input.WithDocumentText(documentId, SourceText.From("// Four\n" + await input.GetDocument(documentId)!.GetTextAsync(cancellationToken)))), "My-1.0.0-C4"),
        ];
        var report = new UpgraderReport("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), steps.Select(x => new UpgradeStepInfo(x.Id, x.Step.Title, null)));

        solution = await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, report, "Test.csproj", new LoggerResult(), CancellationToken.None);

        Assert.Equal([UpgradeStepStatus.Done, UpgradeStepStatus.Done, UpgradeStepStatus.Partial, UpgradeStepStatus.Done], report.Steps.Select(x => x.Status));
        var missed = Assert.Single(report.Steps[2].MissedChanges);
        Assert.Equal((6, "Old → Other"), (missed.Line, missed.Change));
        var line = (await solution.GetDocument(documentId)!.GetTextAsync()).Lines[missed.Line - 1].ToString();
        Assert.StartsWith("New()", line[(missed.Column - 1)..], StringComparison.Ordinal);
    }

    // Against an older build than the code was written for, each change a step makes is to review, placed in the upgraded code
    [Fact]
    public async Task ChangesMadeAgainstAnOlderBuildAreToReview()
    {
        var source = """
            namespace TestNs
            {
                class Target { public void Old() { } }
                class Usage { void A(Target t) => t.Old(); }
            }
            """;
        var (workspace, solution, projectId, documentId) = CreateSolution(source, DocumentationMode.Parse);
        using var _ = workspace;
        List<(CodeStep Step, string Id)> steps =
        [
            (Rewrite(MemberRename("TestNs.Target", "Old", "New")), "My-1.0.0-C1"),
            (Custom("Adds a line", async (input, targets, cancellationToken)
                => input.WithDocumentText(documentId, SourceText.From("// Two\n" + await input.GetDocument(documentId)!.GetTextAsync(cancellationToken)))), "My-1.0.0-C2"),
        ];
        var report = new UpgraderReport("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), steps.Select(x => new UpgradeStepInfo(x.Id, x.Step.Title, null)))
        {
            CodeBuild = new PackageVersion("0.8.0"),
        };

        solution = await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, report, "Test.csproj", new LoggerResult(), CancellationToken.None);

        Assert.Equal([UpgradeStepStatus.Done, UpgradeStepStatus.Done], report.Steps.Select(x => x.Status));
        Assert.All(report.Steps, x => Assert.True(x.IsLeftover));
        var renamed = Assert.Single(report.Steps[0].ChangesToReview);
        Assert.Equal((5, "Old → New"), (renamed.Line, renamed.Change));
        var line = (await solution.GetDocument(documentId)!.GetTextAsync()).Lines[renamed.Line - 1].ToString();
        Assert.StartsWith("New()", line[(renamed.Column - 1)..], StringComparison.Ordinal);
        Assert.Equal((1, "add // Two"), (report.Steps[1].ChangesToReview.Single().Line, report.Steps[1].ChangesToReview.Single().Change));
    }

    // Against a build that may lack API the code uses, or without packages the restore lacks, a name a step changes whose code
    // doesn't bind there, and that the upgrade left, is a place not checked. One bound to a member of the user's own is not what
    // the step changes.
    [Fact]
    public async Task ANameThatDoesNotBindWhereTheStepsRanIsAPlaceNotChecked()
    {
        var source = """
            namespace TestNs
            {
                class Target { }
                class Base { }
                class Usage { void A(Target t) => t.Old(); }
                class Derived : Base { public override void Old() { } }
                class Own { public void Old() { } void B() => Old(); }
            }
            """;
        var (workspace, solution, projectId, _) = CreateSolution(source, DocumentationMode.Parse);
        using var _ = workspace;
        List<(CodeStep Step, string Id)> steps = [(Rewrite(MemberRename("TestNs.Target", "Old", "New")), "My-1.0.0-C1")];
        UpgraderReport Report(string? build) => new("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), steps.Select(x => new UpgradeStepInfo(x.Id, x.Step.Title, null)))
        {
            CodeBuild = build is null ? null : new PackageVersion(build),
        };

        var older = Report("0.8.0");
        await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, older, "Test.csproj", new LoggerResult(), CancellationToken.None);
        var exact = Report(null);
        await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, exact, "Test.csproj", new LoggerResult(), CancellationToken.None);
        var leftOut = Report(null);
        leftOut.PackagesLeftOut = ["Some.Lib"];
        var leftOutLog = new LoggerResult();
        await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, leftOut, "Test.csproj", leftOutLog, CancellationToken.None);

        Assert.Equal([(5, 41, "Old"), (6, 49, "Old")], older.Steps[0].PlacesNotChecked.Select(x => (x.Line, x.Column, x.Name)));
        Assert.True(older.Steps[0].IsLeftover);
        Assert.Equal([(5, 41, "Old"), (6, 49, "Old")], leftOut.Steps[0].PlacesNotChecked.Select(x => (x.Line, x.Column, x.Name)));
        Assert.Contains(leftOutLog.Messages, x => x.Text.Contains("place(s) whose code doesn't bind without [Some.Lib], which its restore lacks: check them by hand.", StringComparison.Ordinal));
        // Against the version the code was written for, code that doesn't bind is a build error
        Assert.Empty(exact.Steps[0].PlacesNotChecked);
    }

    // A change a step makes on the code as the user wrote it, in code an earlier step deleted, is not a change left to make
    [Fact]
    public async Task AChangeInCodeAnEarlierStepDeletedIsNotReported()
    {
        var source = """
            namespace TestNs
            {
                class Target { public void Old() { } }
                class Usage { void A(Target t) => t.Old(); }
            }
            """;
        var (workspace, solution, projectId, documentId) = CreateSolution(source, DocumentationMode.Parse);
        using var _ = workspace;
        List<(CodeStep Step, string Id)> steps =
        [
            (Custom("Deletes the usage", async (input, targets, cancellationToken) =>
            {
                var text = await input.GetDocument(documentId)!.GetTextAsync(cancellationToken);
                var line = text.Lines.Single(x => x.ToString().Contains("class Usage", StringComparison.Ordinal));
                return input.WithDocumentText(documentId, text.WithChanges(new TextChange(line.SpanIncludingLineBreak, "")));
            }), "My-1.0.0-C1"),
            (Rewrite(MemberRename("TestNs.Target", "Old", "New")), "My-1.0.0-C2"),
        ];
        var report = new UpgraderReport("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), steps.Select(x => new UpgradeStepInfo(x.Id, x.Step.Title, null)));

        solution = await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, report, "Test.csproj", new LoggerResult(), CancellationToken.None);

        Assert.DoesNotContain("Usage", (await solution.GetDocument(documentId)!.GetTextAsync()).ToString(), StringComparison.Ordinal);
        Assert.Empty(report.Steps[1].MissedChanges);
        Assert.Equal([UpgradeStepStatus.Done, UpgradeStepStatus.Done], report.Steps.Select(x => x.Status));
    }

    // A file the upgrade can't write stays as it was: the steps that changed it report it left unchanged
    [Fact]
    public async Task AFileThatCantBeWrittenIsReportedLeftUnchanged()
    {
        var source = """
            namespace TestNs
            {
                class Target { public void Old() { } }
                class Usage { void A(Target t) => t.Old(); }
            }
            """;
        var folder = Directory.CreateTempSubdirectory("stride-code-upgrade-").FullName;
        var path = Path.Combine(folder, "Test.cs");
        File.WriteAllText(path, source);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var (workspace, solution, projectId, documentId) = CreateSolution(source, DocumentationMode.Parse, path);
            using var _ = workspace;
            List<(CodeStep Step, string Id)> steps = [(Rewrite(MemberRename("TestNs.Target", "Old", "New")), "My-1.0.0-C1")];
            var report = new UpgraderReport("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), steps.Select(x => new UpgradeStepInfo(x.Id, x.Step.Title, null)));
            var upgraded = await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, report, "Test.csproj", new LoggerResult(), CancellationToken.None);

            var written = await RoslynCodeUpgradeRunner.WriteChangedDocumentsAsync(upgraded, solution, [report], null, new LoggerResult(), CancellationToken.None);

            Assert.Equal(0, written);
            Assert.Equal(source, File.ReadAllText(path));
            var step = Assert.Single(report.Steps);
            Assert.Equal(UpgradeStepStatus.Partial, step.Status);
            Assert.Empty(step.ChangedFiles);
            Assert.Equal(path, Assert.Single(step.FailedUnits).Path);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(2, 3, "C()", "B() → C()")]
    [InlineData(6, 0, "\n    [X]", "add [X]")]
    [InlineData(0, 6, "", "remove A.B();")]
    public void AChangeIsDescribedOnOneLine(int start, int length, string newText, string expected)
    {
        Assert.Equal(expected, RoslynCodeUpgradeRunner.DescribeChange(SourceText.From("A.B();"), new TextChange(new TextSpan(start, length), newText)));
    }

    [Fact]
    public void APlaceIsMappedThroughTheEarlierChanges()
    {
        // "aaa bbb ccc": bbb -> b, then ccc moves 2 to the left, and a span in bbb covers what replaced it
        List<TextChange> changes = [new(new TextSpan(4, 3), "b")];
        Assert.Equal(new TextSpan(6, 3), RoslynCodeUpgradeRunner.MapSpan(new TextSpan(8, 3), changes));
        Assert.Equal(new TextSpan(4, 1), RoslynCodeUpgradeRunner.MapSpan(new TextSpan(5, 1), changes));
        Assert.Equal(new TextSpan(0, 3), RoslynCodeUpgradeRunner.MapSpan(new TextSpan(0, 3), changes));
    }

    [Theory]
    [InlineData(DocumentationMode.Parse)]
    [InlineData(DocumentationMode.None)]
    public async Task MemberRenameRenamesDocumentationReferences(DocumentationMode documentationMode)
    {
        // None: a project that generates no documentation file, whose documentation comments are read as text unless parsed for the upgrade
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public void UnsetRenderTargets() { }
                    /// <summary>Same as <see cref="UnsetRenderTargets"/>.</summary>
                    public void ResetTargets() { }
                }
                class Other
                {
                    public void UnsetRenderTargets() { }
                }
                /// <summary>Calls <see cref="Target.UnsetRenderTargets"/> and <see cref="TestNs.Target.UnsetRenderTargets()"/>, not <see cref="Other.UnsetRenderTargets"/>.</summary>
                class Usage { }
            }
            """;

        var result = await ApplyAsync(source, documentationMode, Rewrite(MemberRename("TestNs.Target", "UnsetRenderTargets", "ResetTargets")));

        Assert.Contains("""/// <summary>Same as <see cref="ResetTargets"/>.</summary>""", result);
        Assert.Contains("""/// <summary>Calls <see cref="Target.ResetTargets"/> and <see cref="TestNs.Target.ResetTargets()"/>, not <see cref="Other.UnsetRenderTargets"/>.</summary>""", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task TypeRenameRenamesEveryReferenceOfTheType()
    {
        var source = """
            using static TestNs.Old;
            using Alias = TestNs.Old;

            namespace TestNs
            {
                enum Old { A, B }
                enum New { A, B }
                class Generic<T> { }
                class OldAttribute : System.Attribute { }
                class NewAttribute : System.Attribute { }
            }
            namespace UserNs
            {
                using TestNs;

                /// <summary>Takes an <see cref="Old"/>.</summary>
                [Old]
                class Usage
                {
                    Old field = Old.A;
                    TestNs.Old A(Old value) => (Old)value;
                    Generic<Old> B() => new Generic<Old>();
                    System.Type C() => typeof(Old);
                    string D() => nameof(Old);
                    Alias F() => Alias.A;
                    object G() => (Old)1;
                }
            }
            """;

        var result = await ApplyAsync(source, DocumentationMode.None, Rewrite(TypeRename("TestNs.Old", "New"), TypeRename("TestNs.OldAttribute", "NewAttribute")));

        Assert.Contains("using static TestNs.New;", result);
        Assert.Contains("using Alias = TestNs.New;", result);
        Assert.Contains("""/// <summary>Takes an <see cref="New"/>.</summary>""", result);
        Assert.Contains("[New]", result);
        Assert.Contains("New field = New.A;", result);
        Assert.Contains("TestNs.New A(New value) => (New)value;", result);
        Assert.Contains("Generic<New> B() => new Generic<New>();", result);
        Assert.Contains("typeof(New)", result);
        Assert.Contains("nameof(New)", result);
        // An alias keeps its name
        Assert.Contains("Alias F() => Alias.A;", result);
        // A number cast to the enum stays, as the values of the new enum may differ
        Assert.Contains("object G() => (Old)1;", result);
        AssertCompiles(result);
    }

    // The 4.6.3 shape: GraphicsResourceUsage became CpuAccess, Default and Immutable both None
    private const string EnumMergeSource = """
        namespace TestNs
        {
            public enum OldUsage { Default, Immutable, Dynamic, Staging }
            public enum CpuAccess { None, Write, Read }
            public class Description { public OldUsage Usage; }
        }

        """;

    private static readonly CodeStep EnumMergeUpgrade = Rewrite(
        TypeRename("TestNs.OldUsage", "CpuAccess"),
        EnumMemberRename("TestNs.OldUsage", "Default", "None"),
        EnumMemberRename("TestNs.OldUsage", "Dynamic", "Write"),
        EnumMemberRename("TestNs.OldUsage", "Staging", "Read"),
        MemberRename("TestNs.Description", "Usage", "CpuAccess", leaveNumericUses: true),
        EnumMemberRename("TestNs.OldUsage", "Immutable", "None", mergedWith: "Default"));

    [Fact]
    public async Task EnumMemberRenameComposesWithTypeRenameAndLeavesNumericUses()
    {
        var source = EnumMergeSource + """
            namespace UserNs
            {
                using TestNs;
                using static TestNs.OldUsage;

                class User
                {
                    OldUsage A() => OldUsage.Dynamic;
                    OldUsage B() => Staging;
                    bool C(OldUsage u) => u == OldUsage.Default;
                    string D() => nameof(OldUsage.Dynamic);
                    void E(Description d) => d.Usage = OldUsage.Staging;
                    int F() => (int)OldUsage.Dynamic;
                    bool G(OldUsage u) => u >= OldUsage.Dynamic;
                    int H(Description d) => (int)d.Usage;
                    bool I(Description d) => d.Usage is > OldUsage.Default;
                }
            }
            """;

        var result = await ApplyAsync(source, EnumMergeUpgrade);

        Assert.Contains("using static TestNs.CpuAccess;", result);
        Assert.Contains("CpuAccess A() => CpuAccess.Write;", result);
        Assert.Contains("CpuAccess B() => Read;", result);
        Assert.Contains("bool C(CpuAccess u) => u == CpuAccess.None;", result);
        Assert.Contains("nameof(CpuAccess.Write)", result);
        Assert.Contains("void E(Description d) => d.CpuAccess = CpuAccess.Read;", result);
        // Uses as numbers stay, so that they don't compile
        Assert.Contains("int F() => (int)CpuAccess.Dynamic;", result);
        Assert.Contains("bool G(CpuAccess u) => u >= CpuAccess.Dynamic;", result);
        Assert.Contains("int H(Description d) => (int)d.Usage;", result);
        Assert.Contains("bool I(Description d) => d.CpuAccess is > CpuAccess.Default;", result);
    }

    [Fact]
    public async Task EnumValueRemoveDropsTheValuesThatGoToAType()
    {
        // The 4.6.3 shape: a Texture has no CpuAccess any more, and its usage was Default, Immutable or Dynamic
        var source = EnumMergeSource + """
            namespace TestNs
            {
                public class Texture { public static Texture New(int size, OldUsage usage = OldUsage.Default) => null; public OldUsage Usage { get; set; } }
                public class Buffer { public static Buffer New(OldUsage usage) => null; }
            }

            namespace UserNs
            {
                using TestNs;

                class User
                {
                    Texture A() => Texture.New(4, OldUsage.Dynamic);
                    Texture B() => Texture.New(4, usage: OldUsage.Default);
                    Texture C(bool b) => Texture.New(4, b ? OldUsage.Default : OldUsage.Staging);
                    void D(Texture t) { t.Usage = OldUsage.Immutable; }
                    Texture E() => new Texture { Usage = OldUsage.Default };
                    Texture F() => Texture.New(4, OldUsage.Staging);
                    Buffer G() => Buffer.New(OldUsage.Dynamic);
                }
            }
            """;
        var upgrade = Rewrite(
            TypeRename("TestNs.OldUsage", "CpuAccess"),
            EnumMemberRename("TestNs.OldUsage", "Dynamic", "Write"),
            EnumMemberRename("TestNs.OldUsage", "Staging", "Read"),
            EnumValueRemove("TestNs.OldUsage", ["Default", "Immutable", "Dynamic"], ["TestNs.Texture"]));

        var result = await ApplyAsync(source, upgrade);

        Assert.Contains("Texture A() => Texture.New(4);", result);
        Assert.Contains("Texture B() => Texture.New(4);", result);
        Assert.DoesNotContain("t.Usage", result);
        Assert.DoesNotContain("Usage = CpuAccess", result);
        // Left for the compile error
        Assert.Contains("Texture.New(4, b ? CpuAccess.Default : CpuAccess.Read)", result);
        Assert.Contains("Texture F() => Texture.New(4, CpuAccess.Read);", result);
        Assert.Contains("Buffer G() => Buffer.New(CpuAccess.Write);", result);
    }

    [Fact]
    public async Task EnumMemberRenameMergesAMemberOnlyWhereItIsCertain()
    {
        var source = EnumMergeSource + """
            namespace UserNs
            {
                using TestNs;
                /// <summary>Not for <see cref="OldUsage.Immutable"/>, but for <see cref="OldUsage.Dynamic"/>.</summary>
                class User
                {
                    OldUsage A() => OldUsage.Immutable;
                    void B(OldUsage u = OldUsage.Immutable) { }
                    void C(bool b) => B(b ? OldUsage.Immutable : OldUsage.Dynamic);
                    Description D() => new Description { Usage = OldUsage.Immutable };
                    bool E(OldUsage u) => u is OldUsage.Default or OldUsage.Immutable;
                    bool F(OldUsage u) => u == OldUsage.Immutable;
                    bool G(object o) => Equals(o, OldUsage.Immutable);
                    int H(OldUsage u)
                    {
                        switch (u)
                        {
                            case OldUsage.Default:
                            case OldUsage.Immutable:
                                return 0;
                            case OldUsage.Dynamic:
                                return 1;
                            default:
                                return 2;
                        }
                    }
                    int I(OldUsage u)
                    {
                        switch (u)
                        {
                            case OldUsage.Default:
                                return 0;
                            case OldUsage.Immutable:
                                return 0;
                            default:
                                return 2;
                        }
                    }
                    int J(OldUsage u)
                    {
                        switch (u)
                        {
                            case OldUsage.Default:
                                return 0;
                            case OldUsage.Immutable:
                                return 1;
                            default:
                                return 2;
                        }
                    }
                    int K(OldUsage u) => u switch
                    {
                        OldUsage.Default => 0,
                        OldUsage.Immutable => 0,
                        _ => 2,
                    };
                    int L(OldUsage u) => u switch
                    {
                        OldUsage.Default => 0,
                        OldUsage.Immutable => 1,
                        _ => 2,
                    };
                }
            }
            """;

        var result = await ApplyAsync(source, EnumMergeUpgrade);
        var squashed = string.Concat(result.Where(x => !char.IsWhiteSpace(x)));

        // Values
        Assert.Contains("CpuAccess A() => CpuAccess.None;", result);
        Assert.Contains("void B(CpuAccess u = CpuAccess.None) { }", result);
        Assert.Contains("B(b ? CpuAccess.None : CpuAccess.Write);", result);
        Assert.Contains("new Description { CpuAccess = CpuAccess.None };", result);
        // Tests the merged member does as well
        Assert.Contains("bool E(CpuAccess u) => u is CpuAccess.None;", result);
        Assert.Contains("caseCpuAccess.None:return0;caseCpuAccess.Write:return1;", squashed);
        Assert.Contains("caseCpuAccess.None:return0;default:return2;", squashed);
        Assert.Contains("CpuAccess.None=>0,_=>2,", squashed);
        // Tests of the member alone stay, so that they don't compile
        Assert.Contains("bool F(CpuAccess u) => u == CpuAccess.Immutable;", result);
        Assert.Contains("Equals(o, CpuAccess.Immutable)", result);
        Assert.Contains("caseCpuAccess.None:return0;caseCpuAccess.Immutable:return1;", squashed);
        Assert.Contains("CpuAccess.None=>0,CpuAccess.Immutable=>1,", squashed);
        Assert.Contains("""/// <summary>Not for <see cref="CpuAccess.Immutable"/>, but for <see cref="CpuAccess.Write"/>.</summary>""", result);
        // The removed labels and arms leave their lines
        Assert.DoesNotContain(result.Split("namespace UserNs")[1].Split('\n').Skip(1), line => line.Trim().Length == 0);
        Assert.Equal(5, result.Split("namespace UserNs")[1].Split("Immutable").Length - 1);
    }

    // A library loaded in two configurations has its files in both projects: a reference in a project that uses the second may come
    // with the symbol of the first, while the document binds the enum of the second
    [Fact]
    public async Task EnumMemberRenameMergesInAProjectThatUsesAnotherConfigurationOfTheLibrary()
    {
        var user = """
            namespace UserNs
            {
                using TestNs;
                class User
                {
                    void B(OldUsage u) { }
                    void C() => B(OldUsage.Immutable);
                    object D() => (OldUsage)1;
                    object E(OldUsage u) => (OldUsage)u;
                }
            }
            """;

        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var libraryPath = Path.Combine(Path.GetTempPath(), "Library.cs");
        var first = AddProject("Library.First", libraryPath, EnumMergeSource);
        var second = AddProject("Library.Second", libraryPath, EnumMergeSource);
        var userDocument = AddProject("User", Path.Combine(Path.GetTempPath(), "User.cs"), user);
        solution = solution.AddProjectReference(userDocument.ProjectId, new Microsoft.CodeAnalysis.ProjectReference(second.ProjectId));
        solution = RoslynCodeUpgradeRunner.ParseDocumentationComments(solution);

        solution = await EnumMergeUpgrade.Upgrade(solution, [first.ProjectId, second.ProjectId, userDocument.ProjectId], CancellationToken.None);
        var result = (await solution.GetDocument(userDocument)!.GetTextAsync()).ToString();

        Assert.Contains("void C() => B(CpuAccess.None);", result);
        Assert.Contains("object D() => (OldUsage)1;", result);
        Assert.Contains("object E(CpuAccess u) => (CpuAccess)u;", result);

        DocumentId AddProject(string name, string filePath, string source)
        {
            var projectId = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), name, name, LanguageNames.CSharp)
                .WithMetadataReferences(FrameworkReferences())
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithParseOptions(new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Parse)));
            var documentId = DocumentId.CreateNewId(projectId);
            solution = solution.AddDocument(documentId, Path.GetFileName(filePath), SourceText.From(source), filePath: filePath);
            return documentId;
        }
    }

    [Fact]
    public async Task PropertyAndMethodSwapsKeepDocumentationReferences()
    {
        // A cref names a property and a method the same way, without the parameter list a method may have
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public bool IsSRgb => true;
                    public bool IsHdr() => true;
                }
                /// <summary>Reads <see cref="Target.IsSRgb"/>, <see cref="Target.IsHdr()"/> and <see cref="Target.IsHdr"/>.</summary>
                class Usage
                {
                    bool A(Target t) => t.IsSRgb && t.IsHdr();
                }
            }
            """;

        var result = await ApplyAsync(source, DocumentationMode.None, Rewrite(PropertyToMethod("TestNs.Target", "IsSRgb"), MethodToProperty("TestNs.Target", "IsHdr")));

        Assert.Contains("""/// <summary>Reads <see cref="Target.IsSRgb"/>, <see cref="Target.IsHdr"/> and <see cref="Target.IsHdr"/>.</summary>""", result);
        Assert.Contains("bool A(Target t) => t.IsSRgb() && t.IsHdr;", result);
    }

    [Fact]
    public async Task FluentCallRemoveDropsTheCallsOfAMethodReturningNothing()
    {
        // The 4.5.1 shape: CommandList.ResetQueryPool went, the pools reset themselves.
        var source = """
            namespace TestNs
            {
                class Pool { }
                class Target
                {
                    public static Target Current() => new();
                    public void ResetQueryPool(Pool pool) { }
                }
                class Other
                {
                    public void ResetQueryPool(Pool pool) { }
                }
                class Usage
                {
                    void A(Target t, Pool p)
                    {
                        t.ResetQueryPool(p);
                        t?.ResetQueryPool(p);
                        Target.Current().ResetQueryPool(p);
                    }
                    void B(Target t, Pool p) => t.ResetQueryPool(p);
                    System.Action C(Target t, Pool p) => () => t.ResetQueryPool(p);
                    void D(Other o, Pool p) => o.ResetQueryPool(p);
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(FluentCallRemove("TestNs.Target", "ResetQueryPool")));

        Assert.DoesNotContain("t.ResetQueryPool", result);
        Assert.DoesNotContain("t?.ResetQueryPool", result);
        // A receiver that is a call keeps its side effects.
        Assert.Contains("Target.Current();", result);
        // The unrelated same-named method is untouched.
        Assert.Contains("o.ResetQueryPool(p)", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task FluentCallRemoveDropsACallWhoseReceiverIsAPropertyChain()
    {
        // The 4.6.3 shape: ResourceGroupAllocator.Flush did nothing and went.
        var source = """
            namespace TestNs
            {
                class Allocator
                {
                    public void Flush() { }
                }
                class QueryManager
                {
                    public void Flush() { }
                }
                class Context
                {
                    public Allocator ResourceGroupAllocator { get; } = new();
                    public QueryManager QueryManager { get; } = new();
                }
                class Usage
                {
                    void A(Context context)
                    {
                        context.ResourceGroupAllocator.Flush();
                        context.QueryManager.Flush();
                    }
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(FluentCallRemove("TestNs.Allocator", "Flush")));

        Assert.DoesNotContain("ResourceGroupAllocator.Flush", result);
        Assert.DoesNotContain("context.ResourceGroupAllocator;", result);
        // The same-named method of another type is untouched.
        Assert.Contains("context.QueryManager.Flush();", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task FluentCallRemoveDropsTheCallsOfEveryOverload()
    {
        // The 4.5.1 shape: CommandList.SetStreamTargets went, with a span overload on Direct3D 11 and an array one elsewhere.
        var source = """
            namespace TestNs
            {
                class Buffer { }
                class Target
                {
                    public void SetStreamTargets(params System.ReadOnlySpan<Buffer> buffers) { }
                    public void SetStreamTargets(params Buffer[] buffers) { }
                }
                class Usage
                {
                    void A(Target t, Buffer b, Buffer[] all)
                    {
                        t.SetStreamTargets(b);
                        t.SetStreamTargets(all);
                        t.SetStreamTargets();
                        t.SetStreamTargets(new System.ReadOnlySpan<Buffer>(all));
                    }
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(FluentCallRemove("TestNs.Target", "SetStreamTargets")));

        Assert.DoesNotContain("t.SetStreamTargets", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task FluentCallRemoveKeepsTheReceiver()
    {
        // The 4.4 shape: Buffer.RecreateWith returned its receiver and went away with the device reset recovery.
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public static Target New() => new();
                    public static Target Make() => new();
                    public Target RecreateWith(int[] data) => this;
                }
                class Other
                {
                    public Other RecreateWith(int[] data) => this;
                }
                class Usage
                {
                    Target A(int[] d) => Target.New().RecreateWith(d);
                    Target B(Target t, int[] d) => t?.RecreateWith(d);
                    Other C(Other o, int[] d) => o.RecreateWith(d);
                    void D(Target t, int[] d)
                    {
                        t.RecreateWith(d);
                        t?.RecreateWith(d);
                        Target.Make().RecreateWith(d);
                        if (t != null) t.RecreateWith(d);
                        for (t.RecreateWith(d); d.Length > 0; t.RecreateWith(d)) { }
                    }
                    void E(Target t, int[] d) => t.RecreateWith(d);
                    Target F(Target t, int[] d) => t.RecreateWith(d);
                    System.Action G(Target t, int[] d) => () => t.RecreateWith(d);
                    System.Func<Target> H(Target t, int[] d) => () => t.RecreateWith(d);
                    async System.Threading.Tasks.Task I(Target t, int[] d) => t.RecreateWith(d);
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(FluentCallRemove("TestNs.Target", "RecreateWith")));

        Assert.Contains("=> Target.New();", result);
        Assert.Contains("=> t;", result);
        // As a statement, a bare receiver goes with the call, and a call receiver stays.
        Assert.DoesNotContain("t.RecreateWith", result);
        Assert.DoesNotContain("t?.RecreateWith", result);
        Assert.Contains("Target.Make();", result);
        Assert.Contains("if (t != null)", result);
        // Where the value is used, the receiver stays; where it is discarded, the call goes.
        Assert.Contains("Target F(Target t, int[] d) => t;", result);
        Assert.Contains("System.Func<Target> H(Target t, int[] d) => () => t;", result);
        // The unrelated same-named method is untouched.
        Assert.Contains("o.RecreateWith(d)", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task AssignmentRemoveDropsAssignmentsAndSubscriptions()
    {
        // The 4.4 shape: GraphicsResourceBase.Reload and the DeviceReset events are gone; user code only ever
        // assigned or subscribed to them.
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public System.Action Reload;
                    public event System.EventHandler DeviceReset;
                }
                class Other
                {
                    public System.Action Reload;
                }
                class Usage
                {
                    void A(Target t)
                    {
                        t.Reload = () => { };
                        t.DeviceReset += (s, e) => { };
                        t.DeviceReset -= (s, e) => { };
                        if (t.Reload != null) t.Reload();
                        if (t != null) t.DeviceReset += (s, e) => { };
                        else t.Reload = null;
                    }
                    void B(Other o)
                    {
                        o.Reload = () => { };
                    }
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(
            AssignmentRemove("TestNs.Target", "Reload"),
            AssignmentRemove("TestNs.Target", "DeviceReset")));

        Assert.DoesNotContain("t.Reload = ", result);
        Assert.DoesNotContain("t.DeviceReset +=", result);
        Assert.DoesNotContain("t.DeviceReset -=", result);
        // A read is left for the user to port, and the unrelated same-named member is untouched.
        Assert.Contains("if (t.Reload != null) t.Reload();", result);
        Assert.Contains("o.Reload = ", result);
        // The body of an if or else without braces cannot be removed: it becomes an empty block.
        Assert.Contains("if (t != null)", result);
        Assert.Contains("else", result);
        AssertCompiles(result);
    }

    [Fact]
    public async Task AssignmentRemoveDropsInitializerEntries()
    {
        // The 4.5 shape: BepuSimulation.MaxStepPerFrame is gone; user code may set it in an object initializer.
        var source = """
            namespace TestNs
            {
                class Target
                {
                    public int MaxStepPerFrame;
                    public int Other;
                }
                record Rec
                {
                    public int MaxStepPerFrame { get; init; }
                    public int Other { get; init; }
                }
                class Holder
                {
                    public Target Inner = new Target();
                }
                class Unrelated
                {
                    public int MaxStepPerFrame;
                }
                class Usage
                {
                    object Only() => new Target { MaxStepPerFrame = 3 };
                    object First() => new Target { MaxStepPerFrame = 3, Other = 1 };
                    object Last() => new Target { Other = 2, MaxStepPerFrame = 3 };
                    Target Implicit() => new() { Other = 3, MaxStepPerFrame = 3, };
                    object MultiLine() => new Target
                    {
                        Other = 4,
                        MaxStepPerFrame = 3,
                    };
                    object Nested() => new Holder { Inner = { MaxStepPerFrame = 3, Other = 5 } };
                    Rec With(Rec r) => r with { MaxStepPerFrame = 3, Other = 6 };
                    object Keep() => new Unrelated { MaxStepPerFrame = 7 };
                }
            }
            """;

        var result = await ApplyAsync(source, Rewrite(
            AssignmentRemove("TestNs.Target", "MaxStepPerFrame"),
            AssignmentRemove("TestNs.Rec", "MaxStepPerFrame")));

        Assert.DoesNotContain("MaxStepPerFrame = 3", result);
        // The other entries stay, wherever the removed one sat.
        for (var i = 1; i <= 6; i++)
            Assert.Contains($"Other = {i}", result);
        // The unrelated same-named member is untouched.
        Assert.Contains("new Unrelated { MaxStepPerFrame = 7 }", result);
        AssertCompiles(result);
    }

    // The 4.5 shape: types with hand-written ParameterKey fields get [EffectKeys], which does not exist at the old version.
    private const string ParameterKeySource = """
        namespace Stride.Rendering
        {
            public abstract class ParameterKey { }
            public sealed class ValueParameterKey<T> : ParameterKey { }
            public static class ParameterKeys { public static ValueParameterKey<T> NewValue<T>() => null; }
        }

        """;

    private const string EffectKeysAttributeSource = """

        namespace Stride.Rendering
        {
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct)]
            public sealed class EffectKeysAttribute : System.Attribute { }
        }
        """;

    private static readonly CodeStep EffectKeysUpgrade = AddAttributeToStaticFieldHolders("Stride.Rendering.ParameterKey", "Stride.Rendering.EffectKeysAttribute");

    [Fact]
    public async Task AddAttributeToStaticFieldHoldersMarksTypesWithStaticKeyFields()
    {
        var source = ParameterKeySource + """
            namespace Game
            {
                using Stride.Rendering;

                /// <summary>Keys.</summary>
                public static class MyKeys
                {
                    public static readonly ValueParameterKey<float> Intensity = ParameterKeys.NewValue<float>();
                }

                [System.Serializable]
                public struct MyStruct
                {
                    private static readonly ValueParameterKey<int> Count = ParameterKeys.NewValue<int>();
                }

                public class Outer
                {
                    public class Nested
                    {
                        public static ValueParameterKey<float> Key;
                    }
                }

                public partial class Split
                {
                    public static ValueParameterKey<float> First;
                }

                public partial class Split
                {
                    public static ValueParameterKey<float> Second;
                }

                public class NotKeys
                {
                    public ValueParameterKey<float> Instance;
                    public static string Text;
                }

                [EffectKeys]
                public class AlreadyMarked
                {
                    public static ValueParameterKey<float> Key;
                }
            }
            """;

        var result = await ApplyAsync(source, EffectKeysUpgrade);

        var expected = ParameterKeySource + """
            namespace Game
            {
                using Stride.Rendering;

                /// <summary>Keys.</summary>
                [EffectKeys]
                public static class MyKeys
                {
                    public static readonly ValueParameterKey<float> Intensity = ParameterKeys.NewValue<float>();
                }

                [EffectKeys]
                [System.Serializable]
                public struct MyStruct
                {
                    private static readonly ValueParameterKey<int> Count = ParameterKeys.NewValue<int>();
                }

                public class Outer
                {
                    [EffectKeys]
                    public class Nested
                    {
                        public static ValueParameterKey<float> Key;
                    }
                }

                [EffectKeys]
                public partial class Split
                {
                    public static ValueParameterKey<float> First;
                }

                public partial class Split
                {
                    public static ValueParameterKey<float> Second;
                }

                public class NotKeys
                {
                    public ValueParameterKey<float> Instance;
                    public static string Text;
                }

                [EffectKeys]
                public class AlreadyMarked
                {
                    public static ValueParameterKey<float> Key;
                }
            }
            """;
        Assert.Equal(expected.ReplaceLineEndings(), result.ReplaceLineEndings());
        AssertCompiles(result + EffectKeysAttributeSource);
    }

    [Fact]
    public async Task AddAttributeToStaticFieldHoldersQualifiesTheAttributeOutOfScopeAndIsIdempotent()
    {
        var source = ParameterKeySource + """
            namespace Game
            {
                public class MyKeys
                {
                    public static readonly Stride.Rendering.ValueParameterKey<float> Intensity = Stride.Rendering.ParameterKeys.NewValue<float>();
                }
            }
            """;

        // The second run sees the attribute written by the first one
        var result = await ApplyAsync(source, EffectKeysUpgrade, EffectKeysUpgrade);

        Assert.Contains("""
                [Stride.Rendering.EffectKeys]
                public class MyKeys
            """.ReplaceLineEndings(), result.ReplaceLineEndings());
        Assert.Equal(1, result.Split("[Stride.Rendering.EffectKeys]").Length - 1);
        AssertCompiles(result + EffectKeysAttributeSource);
    }

    // The Dispatcher before 4.5, with the overloads whose delegates the assembly processor pooled
    private const string OldDispatcherSource = """
        using System.Collections.Generic;
        using Stride.Core.Threading;

        namespace Stride.Core.Threading
        {
            public class ConcurrentCollector<T>
            {
                public T[] Items;
                public int Count;
            }

            public static class Dispatcher
            {
                public delegate void ValueAction<T>(ref T obj);

                public static void For(int fromInclusive, int toExclusive, System.Action<int> action) { }
                public static void For<TLocal>(int fromInclusive, int toExclusive, System.Func<TLocal> initializeLocal, System.Action<int, TLocal> action, System.Action<TLocal> finalizeLocal = null) { }
                public static void ForBatched(int items, System.Action<int, int> executeBatch) { }
                public static void ForEach<T>(T[] collection, System.Action<T> action) { }
                public static void ForEach<T>(System.Collections.Generic.List<T> collection, System.Action<T> action) { }
                public static void ForEach<T, TList>(TList collection, System.Action<T> action) where TList : System.Collections.Generic.IReadOnlyList<T> { }
                public static void ForEach<TKey, TValue>(System.Collections.Generic.Dictionary<TKey, TValue> collection, System.Action<System.Collections.Generic.KeyValuePair<TKey, TValue>> action) { }
                public static void ForEach<TItem, TLocal, TList>(TList collection, System.Func<TLocal> initializeLocal, System.Action<TItem, TLocal> action, System.Action<TLocal> finalizeLocal = null) where TList : System.Collections.Generic.IReadOnlyList<TItem> { }
                public static void ForEach<TKey, TValue, TLocal>(System.Collections.Generic.Dictionary<TKey, TValue> collection, System.Func<TLocal> initializeLocal, System.Action<System.Collections.Generic.KeyValuePair<TKey, TValue>, TLocal> action, System.Action<TLocal> finalizeLocal = null) { }
                public static void ForEach<T>(ConcurrentCollector<T> collection, ValueAction<T> action) { }
            }
        }

        """;

    // The Dispatcher after: the overloads taking a state
    private const string NewDispatcherSource = """
        using System.Collections.Generic;
        using Stride.Core.Threading;

        namespace Stride.Core.Threading
        {
            public static class Dispatcher
            {
                public static void For<TState>(int fromInclusive, int toExclusive, TState state, System.Action<TState, int> action) { }
                public static void ForBatched<TState>(int items, TState state, System.Action<TState, int, int> executeBatch) { }
                public static void ForEach<T, TState>(System.Collections.Generic.IReadOnlyList<T> collection, TState state, System.Action<TState, T> action) { }
            }
        }

        """;

    private static readonly CodeStep DispatcherUpgrade = DispatcherCallbacksToStaticLambdas();

    [Fact]
    public async Task DispatcherCallbacksMoveCapturesToTheState()
    {
        var source = OldDispatcherSource + """
            namespace Game
            {
                public class Processor
                {
                    private readonly List<int> items = new();
                    private int total;

                    private void Process(int value) { }

                    public void Update(int[] hits)
                    {
                        Dispatcher.For(0, 10, i => Process(i));
                        Dispatcher.For(0, 10, i => this.Process(i));
                        Dispatcher.For(0, 10, i => total += i);
                        Dispatcher.For(0, 10, i => System.Console.WriteLine(i));
                        var scale = 2;
                        Dispatcher.ForEach(items, item => Process(item * scale));
                        Dispatcher.ForEach<int, List<int>>(items, delegate (int item) { Process(item); });
                        Dispatcher.ForBatched(hits.Length, (from, toExclusive) =>
                        {
                            for (int i = from; i < toExclusive; i++)
                                hits[i]++;
                        });
                        Dispatcher.ForEach(items, Process);
                    }
                }
            }
            """;

        var result = await ApplyAsync(source, DispatcherUpgrade);

        var expected = OldDispatcherSource + """
            namespace Game
            {
                public class Processor
                {
                    private readonly List<int> items = new();
                    private int total;

                    private void Process(int value) { }

                    public void Update(int[] hits)
                    {
                        Dispatcher.For(0, 10, this, static (state, i) => state.Process(i));
                        Dispatcher.For(0, 10, this, static (state, i) => state.Process(i));
                        Dispatcher.For(0, 10, this, static (state, i) => state.total += i);
                        Dispatcher.For(0, 10, default(object), static (_, i) => System.Console.WriteLine(i));
                        var scale = 2;
                        Dispatcher.ForEach(items, (self: this, scale), static (state, item) => state.self.Process(item * state.scale));
                        Dispatcher.ForEach(items, this, static (state, item) => { state.Process(item); });
                        Dispatcher.ForBatched(hits.Length, hits, static (state, from, toExclusive) =>
                        {
                            for (int i = from; i < toExclusive; i++)
                                state[i]++;
                        });
                        Dispatcher.ForEach(items, this, static (state, value) => state.Process(value));
                    }
                }
            }
            """;
        Assert.Equal(expected.ReplaceLineEndings(), result.ReplaceLineEndings());
        AssertCompiles(result.Replace(OldDispatcherSource, NewDispatcherSource));
    }

    [Fact]
    public async Task DispatcherCallbacksThatCannotMoveAreLeftAlone()
    {
        var user = """
            namespace Game
            {
                public class Processor
                {
                    private readonly List<int> items = new();

                    public void Update(Dictionary<int, int> map, System.Action<int> callback, ConcurrentCollector<int> collector)
                    {
                        // Writes a captured local
                        var count = 0;
                        Dispatcher.For(0, 10, i => count++);
                        // A dictionary with a per-batch local: a loop would index it by key
                        Dispatcher.ForEach(map, () => new List<int>(), (pair, list) => list.Add(pair.Key));
                        // A per-batch local with a range that doesn't start at a constant
                        Dispatcher.For(count, 10, () => new List<int>(), (i, list) => list.Add(i));
                        // Writes its per-item parameter, which the loop would share
                        Dispatcher.For(0, 10, () => new List<int>(), (i, list) => list = null);
                        // Not a lambda nor a method
                        Dispatcher.For(0, 10, callback);
                        // Calls a local function that captures
                        void Log(int i) => System.Console.WriteLine(i + count);
                        Dispatcher.For(0, 10, i => Log(i));
                        // Takes the item by ref
                        Dispatcher.ForEach(collector, (ref int item) => item++);
                    }
                }
            }
            """;
        var source = OldDispatcherSource + user;

        var result = await ApplyAsync(source, DispatcherUpgrade);

        Assert.Equal(source.ReplaceLineEndings(), result.ReplaceLineEndings());
        Assert.Equal(
        [
            "Dispatcher.For → static lambda with a state: the callback writes the captured `count`",
            "Dispatcher.ForEach → static lambda with a state: a dictionary has no index for the loop",
            "Dispatcher.For → static lambda with a state: the range doesn't start at a constant",
            "Dispatcher.For → static lambda with a state: the callback writes its parameter `list`, which the loop would share",
            "Dispatcher.For → static lambda with a state: the callback is neither a lambda nor a method",
            "Dispatcher.For → static lambda with a state: the callback calls the local function `Log`, which isn't static",
            "Dispatcher.ForEach → static lambda with a state: the callback takes the item by `ref`, and the new `ForEach` passes it by value",
        ], (await ReportAsync(source, DispatcherUpgrade)).MissedChanges.Select(x => x.Change));
    }

    // What the runner reports of a step run alone on source
    private static async Task<UpgradeStepResult> ReportAsync(string source, CodeStep step)
    {
        var (workspace, solution, projectId, documentId) = CreateSolution(source, DocumentationMode.Parse);
        using var _ = workspace;
        var report = new UpgraderReport("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), [new UpgradeStepInfo("My-1.0.0-C1", step.Title, null)]);
        await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, [(step, "My-1.0.0-C1")], report, "Test.csproj", new LoggerResult(), CancellationToken.None);
        return Assert.Single(report.Steps);
    }

    // A call left unchanged no longer compiles on the new Dispatcher: the report lists it, at its place in the upgraded code
    [Fact]
    public async Task DispatcherCallbacksLeftAloneAreReported()
    {
        var source = OldDispatcherSource + """
            namespace Game
            {
                public static class Blocked
                {
                    public static int Count()
                    {
                        var blocked = 0;
                        Dispatcher.For(0, 10, i => { blocked = i; });
                        return blocked;
                    }
                }
            }
            """;
        var (workspace, solution, projectId, documentId) = CreateSolution(source, DocumentationMode.Parse);
        using var _ = workspace;
        List<(CodeStep Step, string Id)> steps =
        [
            (Custom("Adds a line", async (input, targets, cancellationToken)
                => input.WithDocumentText(documentId, SourceText.From("// One\n" + await input.GetDocument(documentId)!.GetTextAsync(cancellationToken)))), "My-1.0.0-C1"),
            (DispatcherUpgrade, "My-1.0.0-C2"),
        ];
        var report = new UpgraderReport("My", new PackageVersion("0.9.0"), new PackageVersion("1.0.0"), steps.Select(x => new UpgradeStepInfo(x.Id, x.Step.Title, null)));

        solution = await RoslynCodeUpgradeRunner.ApplyStepsAsync(solution, projectId, steps, report, "Test.csproj", new LoggerResult(), CancellationToken.None);

        Assert.Equal([UpgradeStepStatus.Done, UpgradeStepStatus.Partial], report.Steps.Select(x => x.Status));
        var missed = Assert.Single(report.Steps[1].MissedChanges);
        Assert.Equal("Dispatcher.For → static lambda with a state: the callback writes the captured `blocked`", missed.Change);
        var line = (await solution.GetDocument(documentId)!.GetTextAsync()).Lines[missed.Line - 1].ToString();
        Assert.StartsWith("Dispatcher.For(0, 10, i => { blocked = i; });", line[(missed.Column - 1)..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DispatcherNestedCallbacksMoveTheInnerOne()
    {
        var source = OldDispatcherSource + """
            namespace Game
            {
                public class Processor
                {
                    private readonly List<List<int>> groups = new();

                    private void Process(int value) { }

                    public void Update(System.Action<int> callback)
                    {
                        Dispatcher.ForEach(groups, group => Dispatcher.ForEach(group, item => Process(item)));
                        Dispatcher.ForEach(groups, group => Dispatcher.ForEach(group, callback));
                    }
                }
            }
            """;

        var result = await ApplyAsync(source, DispatcherUpgrade);

        Assert.Contains("Dispatcher.ForEach(groups, group => Dispatcher.ForEach(group, this, static (state, item) => state.Process(item)));", result);
        // The inner call can't move: the outer one does
        Assert.Contains("Dispatcher.ForEach(groups, callback, static (state, group) => Dispatcher.ForEach(group, state));", result);
        Assert.Equal(
        [
            "Dispatcher.ForEach → static lambda with a state: it holds a `Dispatcher` call that moved",
            "Dispatcher.ForEach → static lambda with a state: the callback is neither a lambda nor a method",
        ], (await ReportAsync(source, DispatcherUpgrade)).MissedChanges.Select(x => x.Change));
    }

    [Fact]
    public async Task DispatcherLocalCallbacksBecomeForBatched()
    {
        var source = OldDispatcherSource + """
            namespace Game
            {
                public class Processor
                {
                    private readonly List<int> items = new();
                    private readonly Stack<List<int>> pool = new();

                    private void Process(int value, List<int> scratch) { }

                    public void Update(int count)
                    {
                        Dispatcher.For(0, count, () => pool.Pop(), (i, scratch) =>
                        {
                            if (i % 2 == 0)
                                return;
                            Process(i, scratch);
                        }, scratch => pool.Push(scratch));
                        Dispatcher.ForEach<int, List<int>, List<int>>(items, () => new List<int>(), (item, scratch) => Process(item, scratch));
                    }
                }
            }
            """;

        var result = await ApplyAsync(source, DispatcherUpgrade);

        var expected = OldDispatcherSource + """
            namespace Game
            {
                public class Processor
                {
                    private readonly List<int> items = new();
                    private readonly Stack<List<int>> pool = new();

                    private void Process(int value, List<int> scratch) { }

                    public void Update(int count)
                    {
                        Dispatcher.ForBatched(count, this, static (state, start, endExclusive) =>
                        {
                            var scratch = state.pool.Pop();
                            try
                            {
                                for (int i = start; i < endExclusive; i++)
                                {
                                    if (i % 2 == 0)
                                        continue;
                                    state.Process(i, scratch);
                                }
                            }
                            finally
                            {
                                state.pool.Push(scratch);
                            }
                        });
                        Dispatcher.ForBatched(items.Count, (self: this, collection: items), static (state, start, endExclusive) =>
                        {
                            var scratch = new List<int>();
                            for (int index = start; index < endExclusive; index++)
                            {
                                var item = state.collection[index];
                                state.self.Process(item, scratch);
                            }
                        });
                    }
                }
            }
            """;
        Assert.Equal(expected.ReplaceLineEndings(), result.ReplaceLineEndings());
        AssertCompiles(result.Replace(OldDispatcherSource, NewDispatcherSource));
    }

    [Fact]
    public async Task DispatcherDictionaryCallbackMovesButNoLongerCompiles()
    {
        var source = OldDispatcherSource + """
            namespace Game
            {
                public class Processor
                {
                    private void Process(int key) { }

                    public void Update(Dictionary<int, string> map)
                    {
                        Dispatcher.ForEach(map, pair => Process(pair.Key));
                    }
                }
            }
            """;

        var result = await ApplyAsync(source, DispatcherUpgrade);

        Assert.Contains("Dispatcher.ForEach(map, this, static (state, pair) => state.Process(pair.Key));", result);
        // The author picks a collection with an index
        var syntaxTree = CSharpSyntaxTree.ParseText(result.Replace(OldDispatcherSource, NewDispatcherSource), new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create("Check", [syntaxTree], FrameworkReferences(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Contains(compilation.GetDiagnostics(), x => x.Severity == DiagnosticSeverity.Error && x.Location.SourceTree.GetText().ToString(x.Location.SourceSpan).Contains("ForEach"));
    }

    [Fact]
    public async Task InterfaceMemberAddCompletesOnlyClassesThatImplementTheInterfaceThemselves()
    {
        // The 4.5.3 shape: IInputDevice gained CaptureState, which the engine base classes already provide
        var source = """
            namespace Input
            {
                public sealed class DeviceCaptureState { }
                public interface IInputDevice { string Name { get; } }
                public interface IMouseDevice : IInputDevice { }
                public abstract class DeviceBase : IInputDevice { public string Name => "Base"; }
            }
            namespace TestNs
            {
                class Mouse : Input.IMouseDevice
                {
                    public string Name => "Mouse";

                    void Update() { }
                }
                class DerivedMouse : Mouse { }
                class FromBase : Input.DeviceBase { }
                class Already : Input.IInputDevice
                {
                    public string Name => "Already";
                    public Input.DeviceCaptureState CaptureState => null;
                }
                partial class Split : Input.IInputDevice { }
                partial class Split { public string Name => "Split"; }
                class Other { public string Name => "Other"; }
            }
            """;

        var result = await ApplyAsync(source, InterfaceMemberAdd("Input.IInputDevice", "public DeviceCaptureState CaptureState { get; } = new DeviceCaptureState();", "Input"));

        Assert.StartsWith("using Input;", result);
        // DeviceBase, Mouse and one declaration of Split get the member; a derived class, a class deriving from the base and one that already has it don't
        Assert.Equal(3, result.Split("public DeviceCaptureState CaptureState { get; } = new DeviceCaptureState();").Length - 1);
        Assert.Contains("""
                    public string Name => "Mouse";
                    public DeviceCaptureState CaptureState { get; } = new DeviceCaptureState();

                    void Update() { }
            """, result);
        Assert.Contains("class DerivedMouse : Mouse { }", result);
        Assert.Contains("class FromBase : Input.DeviceBase { }", result);
        Assert.Contains("class Other { public string Name => \"Other\"; }", result);
        AssertCompiles(result);
    }

    // A file made on Linux or macOS, or checked out with eol=lf, keeps its line endings on Windows, and the other way: in the using
    // the step adds, and in the member the formatter places in a class written on one line
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task InterfaceMemberAddKeepsTheLineEndingsOfTheFile(string newLine)
    {
        var source = string.Join(newLine,
            "namespace Input",
            "{",
            "    public sealed class DeviceCaptureState { }",
            "    public interface IInputDevice { string Name { get; } }",
            "}",
            "namespace TestNs",
            "{",
            "    class Mouse : Input.IInputDevice",
            "    {",
            "        public string Name => \"Mouse\";",
            "    }",
            "    class Split : Input.IInputDevice { public string Name => \"Split\"; }",
            "}",
            "");

        var result = await ApplyAsync(source, InterfaceMemberAdd("Input.IInputDevice", "public DeviceCaptureState CaptureState { get; } = new DeviceCaptureState();", "Input"));

        Assert.StartsWith("using Input;", result);
        Assert.Equal(2, result.Split("public DeviceCaptureState CaptureState").Length - 1);
        Assert.Equal(result.Replace("\r\n", "\n").Replace("\n", newLine), result);
    }

    [Fact]
    public async Task PropertyOverrideRenameMovesOverridesToTheNewProperty()
    {
        // The 4.5.3 shape: GamePadDeviceBase.State became non-virtual and subclasses override RawState instead
        const string OldBase = "public abstract class GamePadDeviceBase { public abstract int State { get; } }";
        const string NewBase = "public abstract class GamePadDeviceBase { public int State => RawState; protected abstract int RawState { get; } }";
        var source = $$"""
            namespace Input
            {
                {{OldBase}}
            }
            namespace TestNs
            {
                class Pad : Input.GamePadDeviceBase
                {
                    private int state;

                    public override int State => state;
                }
                class DerivedPad : Pad
                {
                    public override int State => base.State + 1;
                    public int Read() => State;
                }
                abstract class OtherBase { public abstract int State { get; } }
                class Other : OtherBase { public override int State => 0; }
            }
            """;

        var result = await ApplyAsync(source, PropertyOverrideRename("Input.GamePadDeviceBase", "State", "RawState", SyntaxKind.ProtectedKeyword));

        Assert.Contains("protected override int RawState => state;", result);
        // base.State would now call the public State, which calls RawState again
        Assert.Contains("protected override int RawState => base.RawState + 1;", result);
        // Reads of State and overrides of an unrelated State are left alone
        Assert.Contains("public int Read() => State;", result);
        Assert.Contains("class Other : OtherBase { public override int State => 0; }", result);
        AssertCompiles(result.Replace(OldBase, NewBase));
    }

    [Fact]
    public async Task PropertyOverrideRenameMovesAssignmentsToAGetOnlyOverride()
    {
        // GamePadSimulated before 4.5.3: a get-only auto-property override that the class assigns in its constructor
        const string OldBase = "public abstract class GamePadDeviceBase { public abstract int State { get; } }";
        const string NewBase = "public abstract class GamePadDeviceBase { public int State => RawState; protected abstract int RawState { get; } }";
        var source = $$"""
            namespace Input
            {
                {{OldBase}}
            }
            namespace TestNs
            {
                class Pad : Input.GamePadDeviceBase
                {
                    public Pad(bool reset)
                    {
                        State = 1;
                        if (reset)
                            this.State = 0;
                    }

                    public override int State { get; }
                }
            }
            """;

        var result = await ApplyAsync(source, PropertyOverrideRename("Input.GamePadDeviceBase", "State", "RawState", SyntaxKind.ProtectedKeyword));

        Assert.Contains("protected override int RawState { get; }", result);
        Assert.Contains("RawState = 1;", result);
        Assert.Contains("this.RawState = 0;", result);
        AssertCompiles(result.Replace(OldBase, NewBase));
    }

    [Fact]
    public async Task MethodOverrideRenameMovesOverridesToTheNewMethod()
    {
        // The 4.5.4 shape: TouchController.IsPressed became non-virtual and backends override IsRawPressed instead
        const string OldBase = "public abstract class TouchController { public abstract bool IsPressed(int button); }";
        const string NewBase = "public abstract class TouchController { public bool IsPressed(int button) => IsRawPressed(button); protected abstract bool IsRawPressed(int button); }";
        var source = $$"""
            namespace VR
            {
                {{OldBase}}
            }
            namespace TestNs
            {
                class Hand : VR.TouchController
                {
                    public override bool IsPressed(int button) => button == 0;
                }
                class DerivedHand : Hand
                {
                    public override bool IsPressed(int button) => base.IsPressed(button) || button == 1;
                    public bool Read() => IsPressed(2);
                }
                abstract class OtherBase { public abstract bool IsPressed(int button); }
                class Other : OtherBase { public override bool IsPressed(int button) => false; }
            }
            """;

        var result = await ApplyAsync(source, MethodOverrideRename("VR.TouchController", "IsPressed", "IsRawPressed", SyntaxKind.ProtectedKeyword));

        Assert.Contains("protected override bool IsRawPressed(int button) => button == 0;", result);
        // base.IsPressed would now call the public IsPressed, which calls IsRawPressed again
        Assert.Contains("protected override bool IsRawPressed(int button) => base.IsRawPressed(button) || button == 1;", result);
        // Calls of IsPressed and overrides of an unrelated IsPressed are left alone
        Assert.Contains("public bool Read() => IsPressed(2);", result);
        Assert.Contains("class Other : OtherBase { public override bool IsPressed(int button) => false; }", result);
        AssertCompiles(result.Replace(OldBase, NewBase));
    }

    [Fact]
    public async Task CombineRunsEachMigrationAsOneStep()
    {
        const string OldBase = "public abstract class TouchController { public abstract float Trigger { get; } public abstract bool IsPressed(int button); }";
        const string NewBase = "public abstract class TouchController { public float Trigger => RawTrigger; protected abstract float RawTrigger { get; } public bool IsPressed(int button) => IsRawPressed(button); protected abstract bool IsRawPressed(int button); }";
        var source = $$"""
            namespace VR
            {
                {{OldBase}}
            }
            namespace TestNs
            {
                class Hand : VR.TouchController
                {
                    public override float Trigger => 1;
                    public override bool IsPressed(int button) => Trigger > 0;
                }
            }
            """;

        var step = Combine("Move the overrides",
            PropertyOverrideRename("VR.TouchController", "Trigger", "RawTrigger", SyntaxKind.ProtectedKeyword),
            MethodOverrideRename("VR.TouchController", "IsPressed", "IsRawPressed", SyntaxKind.ProtectedKeyword) with { MayChangeBehaviour = true });
        var result = await ApplyAsync(source, step);

        Assert.Equal("Move the overrides", step.Title);
        Assert.True(step.MayChangeBehaviour);
        Assert.Contains("protected override float RawTrigger => 1;", result);
        // The second migration runs on the code the first one changed
        Assert.Contains("protected override bool IsRawPressed(int button) => Trigger > 0;", result);
        AssertCompiles(result.Replace(OldBase, NewBase));
    }

    [Fact]
    public void EachFactoryNamesWhatItsReferencesHave()
    {
        Assert.Equal(["Old"], Rewrite(MemberRename("TestNs.Target", "Old", "New")).Names);
        Assert.Equal(["Dynamic"], Rewrite(EnumMemberRename("TestNs.Usage", "Dynamic", "Write", mergedWith: "None")).Names);
        Assert.Equal(["Staging", "Dynamic"], Rewrite(EnumValueRemove("TestNs.Usage", ["Staging", "Dynamic"], ["TestNs.Texture"])).Names);
        Assert.Equal(["IsSRgb"], Rewrite(MethodToProperty("TestNs.Target", "IsSRgb")).Names);
        Assert.Equal(["Free"], Rewrite(StaticMemberMove("TestNs.Utilities", "Free", "TestNs.MemoryUtilities")).Names);
        // A constructor isn't named where it is called, the parameter of a named argument is
        Assert.Equal(["count"], Rewrite(ParameterRename("TestNs.Target", ".ctor", "count", "indexCount")).Names);
        Assert.Null(Rewrite(MemberRename("TestNs.Target", "op_Addition", "op_Subtraction")).Names);
        // An attribute is written with or without its suffix; a generic type without its arity
        Assert.Equal(["ThingAttribute", "Thing"], Rewrite(TypeRename("TestNs.ThingAttribute", "TestNs.OtherAttribute")).Names);
        Assert.Equal(["Box"], Rewrite(TypeRename("TestNs.Box`1", "TestNs.Crate`1")).Names);
        Assert.Equal(["SharpDX", "Shaders"], RemoveUnusedUsings("SharpDX", "Stride.Core.Shaders").Names);
        Assert.Equal(["State"], PropertyOverrideRename("TestNs.Device", "State", "RawState", SyntaxKind.ProtectedKeyword).Names);
        Assert.Equal(["For", "ForEach", "ForBatched"], DispatcherCallbacksToStaticLambdas().Names);

        // A step made of parts has the names of all of them, unless one can't name its own
        Assert.Equal(["Old", "Other"], Rewrite(MemberRename("TestNs.Target", "Old", "New"), MemberRename("TestNs.Target", "Other", "Next")).Names);
        Assert.Equal(["Old", "State"], Combine("Both", Rewrite(MemberRename("TestNs.Target", "Old", "New")), PropertyOverrideRename("TestNs.Device", "State", "RawState", SyntaxKind.ProtectedKeyword)).Names);
        var unnamed = new SymbolRewrite(_ => [], (_, _, _) => { }) { Description = "Change the code" };
        Assert.Null(Rewrite(MemberRename("TestNs.Target", "Old", "New"), unnamed).Names);
        Assert.Null(Combine("Both", Rewrite(MemberRename("TestNs.Target", "Old", "New")), Custom("Change the code", (solution, _, _) => Task.FromResult(solution))).Names);
        Assert.Equal(["Old"], (Rewrite(MemberRename("TestNs.Target", "Old", "New")) with { MayChangeBehaviour = true }).Names);

        // Their matches are found through the types: a derived type, an implementation, needs no name of them
        Assert.Null(InterfaceMemberAdd("TestNs.IDevice", "public int Count { get; }", "TestNs").Names);
        Assert.Null(AddAttributeToStaticFieldHolders("TestNs.Key", "TestNs.KeysAttribute").Names);
        Assert.Null(Custom("Change the code", (solution, _, _) => Task.FromResult(solution)).Names);
    }

    [Fact]
    public void TheScanFindsIdentifiersNotCommentsOrStrings()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("stride-code-scan-").FullName, "Script.cs");
        try
        {
            File.WriteAllText(file, """
                // Old, in a comment
                /// <summary>Calls <see cref="Target.Old"/>.</summary>
                [Thing]
                class Script
                {
                    string name = "Old";
                    string Text(Target target) => $"{target.Old()}";
                #if NOT_DEFINED_HERE
                    void Hidden() => Gone();
                #endif
                }
                """);

            var places = CodeNameScan.Find([file, file + ".missing"], new HashSet<string> { "Old", "Thing", "ThingAttribute", "Gone", "Missing" });

            // The cref and the interpolation; then the attribute as written, and the code a #if leaves out
            Assert.Equal([2, 7], places["Old"].Select(x => x.Line));
            Assert.Equal([3], places["Thing"].Select(x => x.Line));
            Assert.Equal([9], places["Gone"].Select(x => x.Line));
            Assert.Equal(file, places["Old"][0].Path);
            Assert.False(places.ContainsKey("ThingAttribute"));
            Assert.False(places.ContainsKey("Missing"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Fact]
    public void OnlyTheStepsWhoseNamesTheCodeHasRun()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(StridePackageUpgrader).Module.ModuleHandle);
        var upgrader = AssetRegistry.GetPackageUpgrader("Stride.Engine");
        var from = new PackageVersion("4.5.4");
        var file = Path.Combine(Directory.CreateTempSubdirectory("stride-code-plan-").FullName, "Script.cs");
        try
        {
            File.WriteAllText(file, "class Script { Stride.VirtualReality.VRApi Api => Stride.VirtualReality.VRApi.Oculus; }\n");
            var report = new UpgraderReport(upgrader.Attribute.Name, from, upgrader.Attribute.UpdatedVersionRange.MinVersion, upgrader.GetUpgradeSteps(from));
            var item = new PendingCodeUpgrade(upgrader, new UFile(Path.ChangeExtension(file, ".csproj")), from) { Report = report, SourceFiles = [file] };

            var plan = RoslynCodeUpgradeRunner.CreatePlan(item);

            // The step of VRApi.Oculus runs; the one of the VR compositing types, which the code doesn't name, is not needed
            Assert.Contains("Stride-4.5.10-C3", plan.Steps.Select(x => x.Id));
            Assert.DoesNotContain("Stride-4.5.10-C2", plan.Steps.Select(x => x.Id));
            Assert.Equal(UpgradeStepStatus.NotRun, report.Find("Stride-4.5.10-C3")!.Status);
            Assert.Equal(UpgradeStepStatus.NotNeeded, report.Find("Stride-4.5.10-C2")!.Status);
            Assert.Equal([1], plan.Places["Oculus"].Select(x => x.Line));

            // Without the files, every step runs
            var unknown = RoslynCodeUpgradeRunner.CreatePlan(new PendingCodeUpgrade(upgrader, item.ProjectFullPath, from));
            Assert.Contains("Stride-4.5.10-C2", unknown.Steps.Select(x => x.Id));

            // Upgraded without its code steps: each lists the places of its names
            new RoslynCodeUpgradeRunner().ReportPlaces(item, new LoggerResult());
            Assert.Contains((1, 79, "Oculus"), report.Find("Stride-4.5.10-C3")!.PlacesNotChecked.Select(x => (x.Line, x.Column, x.Name)));
            Assert.Empty(report.Find("Stride-4.5.10-C2")!.PlacesNotChecked);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    // A math library, and the one that replaces it: other names, results returned instead of given through out parameters,
    // no method that changes its instance, and a product of quaternions with another meaning
    private const string OldMathLibrary = """
        namespace Old
        {
            public struct Vec
            {
                public float X, Y;
                public Vec(float x, float y) { X = x; Y = y; }
                public Vec(float[] values) { X = values[0]; Y = values[1]; }
                public static readonly Vec Zero = new Vec();
                public void Normalize() { }
                public static Vec Normalize(Vec value) => value;
                public static void Normalize(ref Vec value, out Vec result) { result = value; }
                public static Vec Add(Vec left, Vec right) => left;
                public static void Add(ref Vec left, ref Vec right, out Vec result) { result = left; }
                public static void Split(ref Vec value, out float x, out float y) { x = 0; y = 0; }
                public static void OnlyOut(ref Vec value, out Vec result) { result = value; }
                public static Vec Scale(Vec value, float factor) => value;
                public static void Scale(ref Vec value, float factor, out Vec result) { result = value; }
                public void Clamp() { }
                public static Vec Clamp(Vec value) => value;
                public static Small Shrink(Vec value) => new Small();
                public static void Shrink(ref Vec value, out Small result) { result = new Small(); }
                public static explicit operator Small(Vec value) => new Small();
                public static bool operator ==(Vec left, Vec right) => true;
                public static bool operator !=(Vec left, Vec right) => false;
                public bool Equals(Vec other) => true;
                public bool EqualsStrict(Vec other) => true;
                public override bool Equals(object other) => true;
                public override int GetHashCode() => 0;
                public override string ToString() => "";
                public string ToString(string format, System.IFormatProvider formatProvider) => "";
            }
            public struct Small { public float X; }
            public struct Quat
            {
                public float W;
                public static Quat operator *(Quat left, Quat right) => left;
                public static Quat operator *(Quat left, float right) => left;
                public static Quat Multiply(Quat left, Quat right) => left;
                public static Quat Multiply(Quat left, float right) => left;
                public static void Multiply(ref Quat left, ref Quat right, out Quat result) { result = left; }
            }
            public struct Mat
            {
                public float M11;
                public static Mat RotationX(float angle) => new Mat();
                public static void RotationX(float angle, out Mat result) { result = new Mat(); }
                public static Mat Invert(Mat value) => value;
                public static void Invert(ref Mat value, out Mat result) { result = value; }
                public void Invert() { }
                public Vec TranslationVector { get; set; }
                public Vec Up { get; set; }
                public float this[int index] { get => M11; set => M11 = value; }
            }
        }
        """;

    private const string NewMathLibrary = """
        namespace Old
        {
            public struct Unrelated { }
        }
        namespace New
        {
            public struct Vec
            {
                public float X, Y;
                public Vec(float x, float y) { X = x; Y = y; }
                public static Vec Zero => default;
                public static Vec Create(float[] values) => default;
                public static Vec NormalizeSafe(Vec value) => value;
                public static Vec Add(Vec left, Vec right) => left;
                public static void Split(ref Vec value, out float x, out float y) { x = 0; y = 0; }
                public static void OnlyOut(ref Vec value, out Vec result) { result = value; }
                public Small AsSmall() => default;
                public static bool operator ==(Vec left, Vec right) => true;
                public static bool operator !=(Vec left, Vec right) => false;
                public bool Equals(Vec other) => true;
                public override bool Equals(object other) => true;
                public override int GetHashCode() => 0;
            }
            public struct Small
            {
                public float X;
                public static Small FromVec(Vec value) => default;
            }
            public struct Quat
            {
                public float W;
                public static Quat operator *(Quat left, Quat right) => left;
                public static Quat operator *(Quat left, float right) => left;
                public static Quat Concatenate(Quat left, Quat right) => left;
                public static Quat Multiply(Quat left, float right) => left;
            }
            public struct Mat4
            {
                public float M11;
                public static Mat4 CreateRotationX(float angle) => default;
                public static bool Invert(Mat4 matrix, out Mat4 result) { result = matrix; return true; }
                public Vec Translation { get; set; }
                public float this[int row, int column] { get => M11; set => M11 = value; }
            }
            public static class Extensions
            {
                extension(Mat4)
                {
                    public static bool InvertSafe(in Mat4 matrix, out Mat4 result) { result = matrix; return true; }
                }
                extension(ref Mat4 matrix)
                {
                    public void SetUp(Vec value) { }
                }
                extension(Vec)
                {
                    public static Vec Scale(Vec value, float factor) => value;
                    public static void Scale(ref Vec value, float factor, out Vec result) { result = value; }
                    public static Vec Clamp(Vec value) => value;
                }
                extension(ref Vec value)
                {
                    public void Clamp() { }
                }
                extension(Vec value)
                {
                    public bool NearEquals(Vec other) => true;
                }
            }
        }
        """;

    private static TypeMigration MathMigration() => new TypeMigration()
        .Type("Old.Vec", "New.Vec")
        .Type("Old.Small", "New.Small")
        .Type("Old.Quat", "New.Quat")
        .Type("Old.Mat", "New.Mat4")
        .Rename("Old.Vec", "Normalize", "NormalizeSafe")
        .Rename("Old.Mat", "RotationX", "CreateRotationX")
        .ToOutCall("Old.Mat", "Invert", "InvertSafe", "Mat4.Invert({0}, out var {result}) ? {result} : default", "inverse")
        .Rename("Old.Mat", "TranslationVector", "Translation")
        .Rename("Old.Quat", "Multiply", "Concatenate", "Old.Quat", "Old.Quat")
        .OperatorToCall("Old.Quat", "op_Multiply", "Concatenate")
        .ConstructorToCall("Old.Vec", ["float[]"], "Create")
        .CastToCall("Old.Vec", "Old.Small", "AsSmall")
        .Move("Old.Vec", "Shrink", ["Old.Vec"], "Old.Small", "Old.Small", "FromVec")
        .LinearIndexer("Old.Mat", 4)
        .SetterToCall("Old.Mat", "Up", "SetUp")
        .OperatorToInstanceCall("Old.Vec", "op_Equality", "NearEquals")
        .OperatorToInstanceCall("Old.Vec", "op_Inequality", "NearEquals", negate: true)
        .Rename("Old.Vec", "Equals", "NearEquals", "Old.Vec")
        .Rename("Old.Vec", "EqualsStrict", "Equals");

    [Fact]
    public async Task MigrateTypesRewritesCallsToTheFormsOfTheNewTypes()
    {
        const string Usage = """
            using Old;

            namespace TestNs
            {
                class Usage
                {
                    Vec field;
                    Mat[] matrices = new Mat[2];
                    int index;

                    void Run(Vec a, Vec b, Quat p, Quat q)
                    {
                        var sum = Vec.Zero;
                        Vec.Add(ref a, ref b, out sum);
                        Vec.Add(ref a, ref b, out var other);
                        Vec.Normalize(ref a, out Vec unit);
                        field.Normalize();
                        matrices[1].Invert();
                        Vec.Split(ref a, out var x, out var y);
                        Vec.OnlyOut(ref a, out var kept);
                        // The new type has no Scale or Clamp of its own: these come over in all their forms
                        Vec.Scale(ref a, 2.0f, out var scaled);
                        field.Clamp();

                        var r = p * q * p;
                        r *= q;
                        r = r * 2.0f;
                        Quat.Multiply(ref p, ref q, out r);
                        r = Quat.Multiply(p, 0.5f);

                        Mat.RotationX(1.0f, out var rotation);
                        var m = Mat.Invert(Mat.RotationX(2.0f));
                        m.TranslationVector = new Vec(new[] { 1.0f, 2.0f });
                        var small = (Small)a;
                        var small2 = (Small)Vec.Normalize(Vec.Add(a, b));
                        Old.Vec qualified = new Old.Vec(1, 2);

                        var shrunk = Vec.Shrink(a);
                        Vec.Shrink(ref a, out shrunk);
                        var element = m[6];
                        m[index + 1] = element;
                        m.Up = Vec.Normalize(a);

                        var same = a == b || Vec.Add(a, b) != field;
                        var typed = a.Equals(b) && a.EqualsStrict(b) && a.Equals((object)b);
                    }
                }
            }
            """;
        const string Expected = """
            using Old;
            using New;

            namespace TestNs
            {
                class Usage
                {
                    Vec field;
                    Mat4[] matrices = new Mat4[2];
                    int index;

                    void Run(Vec a, Vec b, Quat p, Quat q)
                    {
                        var sum = Vec.Zero;
                        sum = Vec.Add(a, b);
                        var other = Vec.Add(a, b);
                        Vec unit = Vec.NormalizeSafe(a);
                        field = Vec.NormalizeSafe(field);
                        Mat4.InvertSafe(matrices[1], out matrices[1]);
                        Vec.Split(ref a, out var x, out var y);
                        Vec.OnlyOut(ref a, out var kept);
                        // The new type has no Scale or Clamp of its own: these come over in all their forms
                        Vec.Scale(ref a, 2.0f, out var scaled);
                        field.Clamp();

                        var r = Quat.Concatenate(Quat.Concatenate(p, q), p);
                        r = Quat.Concatenate(r, q);
                        r = r * 2.0f;
                        r = Quat.Concatenate(p, q);
                        r = Quat.Multiply(p, 0.5f);

                        var rotation = Mat4.CreateRotationX(1.0f);
                        Mat4.InvertSafe(Mat4.CreateRotationX(2.0f), out var m);
                        m.Translation = Vec.Create(new[] { 1.0f, 2.0f });
                        var small = a.AsSmall();
                        var small2 = Vec.NormalizeSafe(Vec.Add(a, b)).AsSmall();
                        New.Vec qualified = new New.Vec(1, 2);

                        var shrunk = Small.FromVec(a);
                        shrunk = Small.FromVec(a);
                        var element = m[1, 2];
                        m[(index + 1) / 4, (index + 1) % 4] = element;
                        m.SetUp(Vec.NormalizeSafe(a));

                        var same = a.NearEquals(b) || !Vec.Add(a, b).NearEquals(field);
                        var typed = a.NearEquals(b) && a.Equals(b) && a.Equals((object)b);
                    }
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        var usage = result[..result.IndexOf("namespace Old", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
        AssertCompiles(Expected + Environment.NewLine + NewMathLibrary);
    }

    [Fact]
    public async Task MigrateTypesReportsACompoundAssignmentItCantRewrite()
    {
        const string Usage = """
            using Old;

            namespace TestNs
            {
                class Transform { public Quat Rotation; }

                class Usage
                {
                    Transform Get() => new Transform();

                    void Run(Quat q)
                    {
                        // Still compiles, with the operator of the new type
                        Get().Rotation *= q;
                        // Not replaced by a method: the new operator gives the same
                        Get().Rotation *= 2.0f;
                    }
                }
            }
            """;

        var report = await ReportAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        Assert.Equal(["Quat *= → Quat.Concatenate: the left side can't be written twice, and the new `*=` can give another result"], report.MissedChanges.Select(x => x.Change));
    }

    [Fact]
    public async Task MigrateTypesReportsAComparisonWithANullableValue()
    {
        const string Usage = """
            using Old;

            namespace TestNs
            {
                class Usage
                {
                    bool Run(Vec a, Vec? maybe, Vec? other)
                    {
                        // Still compile, with the operators of the new type
                        var compared = maybe == a || maybe != other;
                        // The new operator gives the same with null
                        return compared || maybe == null || maybe != default;
                    }
                }
            }
            """;

        var report = await ReportAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        Assert.Equal(
            [
                "Vec == → Vec.NearEquals: a side is not a plain Vec, such as a nullable one, and the new `==` can give another result",
                "Vec != → Vec.NearEquals: a side is not a plain Vec, such as a nullable one, and the new `!=` can give another result",
            ], report.MissedChanges.Select(x => x.Change));
    }

    [Fact]
    public async Task MigrateTypesGivesAResultThroughOutWhereTheNewMethodDoes()
    {
        const string Usage = """
            using Old;

            namespace TestNs
            {
                class Holder { public Mat Value { get; set; } }

                class Usage
                {
                    Mat field;

                    void Run(Mat a, Mat b, Holder holder, bool condition)
                    {
                        Mat.Invert(ref a, out b);
                        Mat.Invert(ref a, out var declared);
                        a.Invert();
                        Mat typed = Mat.Invert(a); // Kept
                        b = Mat.Invert(a);
                        field = Mat.Invert(Mat.Invert(b));
                        Mat.Invert(a);
                        // A property is no out argument, and a call inside an expression has no statement of its own
                        holder.Value = Mat.Invert(a);
                        Use(Mat.Invert(a), Mat.Invert(b));
                        var chosen = condition ? Mat.Invert(a) : b;
                        var text = $"{Mat.Invert(a)}";
                        var inverse5 = a;
                    }

                    Mat Other(Mat inverse) => Mat.Invert(inverse);

                    void Use(Mat a, Mat b) { }
                }
            }
            """;
        const string Expected = """
            using Old;
            using New;

            namespace TestNs
            {
                class Holder { public Mat4 Value { get; set; } }

                class Usage
                {
                    Mat4 field;

                    void Run(Mat4 a, Mat4 b, Holder holder, bool condition)
                    {
                        Mat4.InvertSafe(a, out b);
                        Mat4.InvertSafe(a, out var declared);
                        Mat4.InvertSafe(a, out a);
                        Mat4.InvertSafe(a, out Mat4 typed); // Kept
                        Mat4.InvertSafe(a, out b);
                        Mat4.InvertSafe(Mat4.Invert(b, out var inverse) ? inverse : default, out field);
                        Mat4.InvertSafe(a, out _);
                        // A property is no out argument, and a call inside an expression has no statement of its own
                        holder.Value = Mat4.Invert(a, out var inverse2) ? inverse2 : default;
                        Use(Mat4.Invert(a, out var inverse3) ? inverse3 : default, Mat4.Invert(b, out var inverse4) ? inverse4 : default);
                        var chosen = condition ? (Mat4.Invert(a, out var inverse6) ? inverse6 : default) : b;
                        var text = $"{(Mat4.Invert(a, out var inverse7) ? inverse7 : default)}";
                        var inverse5 = a;
                    }

                    Mat4 Other(Mat4 inverse) => Mat4.Invert(inverse, out var inverse2) ? inverse2 : default;

                    void Use(Mat4 a, Mat4 b) { }
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        var usage = result[..result.IndexOf("namespace Old", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
        AssertCompiles(Expected + Environment.NewLine + NewMathLibrary);
    }

    [Fact]
    public async Task MigrateTypesKeepsTheReturningTwinAndGivesValuesToReadOnlyReferences()
    {
        const string Usage = """
            using Old;

            namespace TestNs
            {
                class Usage
                {
                    void Run(Vec a, Vec b)
                    {
                        Vec.Blend(ref a, ref b, out var blended);
                        Vec.Blend(in a, in b, out b);
                        // No twin returns this result
                        Vec.Solo(ref a, out var solo);
                        var sum = Vec.Sum(ref a, in b);
                        // This one writes its argument
                        Vec.Fill(ref a);
                    }
                }
            }
            """;
        const string OldLibrary = """
            namespace Old
            {
                public struct Vec
                {
                    public float X;
                    public static void Blend(ref readonly Vec a, ref readonly Vec b, out Vec result) { result = a; }
                    public static Vec Blend(Vec a, Vec b) => a;
                    public static void Solo(ref readonly Vec a, out Vec result) { result = a; }
                    public static float Sum(ref readonly Vec a, in Vec b) => 0;
                    public static void Fill(ref Vec a) { }
                }
            }
            """;
        const string NewLibrary = """
            namespace Old
            {
                public static class Extensions
                {
                    extension(New.Vec)
                    {
                        public static New.Vec Blend(New.Vec a, New.Vec b) => a;
                        public static void Solo(in New.Vec a, out New.Vec result) { result = a; }
                        public static float Sum(New.Vec a, in New.Vec b) => 0;
                        public static void Fill(ref New.Vec a) { }
                    }
                }
            }
            namespace New
            {
                public struct Vec { public float X; }
            }
            """;
        const string Expected = """
            using Old;
            using New;

            namespace TestNs
            {
                class Usage
                {
                    void Run(Vec a, Vec b)
                    {
                        var blended = Vec.Blend(a, b);
                        b = Vec.Blend(a, b);
                        // No twin returns this result
                        Vec.Solo(a, out var solo);
                        var sum = Vec.Sum(a, b);
                        // This one writes its argument
                        Vec.Fill(ref a);
                    }
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + OldLibrary, MigrateTypes("Migrate the types", new TypeMigration().Type("Old.Vec", "New.Vec").ReturningTwinsOnly()));

        var usage = result[..result.IndexOf("namespace Old", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
        AssertCompiles(Expected + Environment.NewLine + NewLibrary);
    }

    [Fact]
    public async Task MigrateTypesWritesTheExpressionsTheMigrationGives()
    {
        const string Usage = """
            using Old;

            namespace TestNs
            {
                class Usage
                {
                    string Run(Vec a, Quat q, int i)
                    {
                        var size = Vec.Size;
                        var unit = a.IsUnit;
                        var angles = Vec.FromRotation(q);
                        Vec.FromRotation(ref q, out var other);
                        var along = Vec.Along(a, 2.0f);
                        // A member the rule names needs less
                        var alongOne = Vec.Along(Vec.One, 2.0f) + Vec.Along(Vec.MakeUnit(a), 2.0f);
                        Vec.Along(ref a, 2.0f, out var alongToo);
                        var down = Vec.Down(a);
                        // A method that only gives its result through out
                        Vec.FromNumber(3.0f, out var three);
                        Vec.FromNumber(4.0f, out three);
                        q.Turn(ref a);
                        a.Flip();
                        var plus = +a;
                        var ratio = a / a;
                        // A value the expression names twice is computed once
                        var ratioOnce = a / Vec.MakeUnit(a);
                        a.Half = 2.0f;
                        Vec.Split(a, out var x, out var y);
                        Vec.Split(a, out x, out y);
                        var same = new Vec(2.0f);
                        var first = a[0];
                        a[1] = first;
                        var any = a[i];
                        // No member has an index that is not a constant
                        a[i] = first;
                        return $"{a:F2} {a}";
                    }
                }
            }
            """;
        const string OldLibrary = """
            namespace Old
            {
                public struct Vec
                {
                    public float X, Y;
                    public Vec(float value) { X = value; Y = value; }
                    public Vec(float x, float y) { X = x; Y = y; }
                    public static readonly int Size = 8;
                    public static readonly Vec One = new Vec(1, 1);
                    public static Vec Along(Vec direction, float length) => default;
                    public static Vec MakeUnit(Vec value) => value;
                    public static Vec operator +(Vec left, Vec right) => left;
                    public static Vec Down(Vec value) => value;
                    public void Flip() { }
                    public static Vec operator +(Vec value) => value;
                    public static Vec operator /(Vec left, Vec right) => left;
                    public float Half { get => X; set => X = value; }
                    public static void Split(Vec value, out float x, out float y) { x = 0; y = 0; }
                    public static void FromNumber(float value, out Vec result) { result = default; }
                    public static void Along(ref readonly Vec direction, float length, out Vec result) { result = default; }
                    public bool IsUnit => true;
                    public float this[int index] { get => X; set => X = value; }
                    public static Vec FromRotation(Quat rotation) => default;
                    public static void FromRotation(ref readonly Quat rotation, out Vec result) { result = default; }
                    public string ToString(string format, System.IFormatProvider provider) => "";
                }
                public struct Quat
                {
                    public float W;
                    public readonly void Turn(ref Vec value) { }
                }
            }
            """;
        const string NewLibrary = """
            namespace Old
            {
                public static class Extensions
                {
                    extension(New.Vec value)
                    {
                        public bool NearEquals(New.Vec other) => true;
                        public New.Wide AsWide() => default;
                        public New.Vec Unit() => default;
                        public (float, float) Parts => default;
                        public string ToString(string format, System.IFormatProvider provider) => "";
                    }
                    extension(New.Quat rotation)
                    {
                        public New.Vec Angles => default;
                    }
                }
            }
            namespace New
            {
                public struct Vec
                {
                    public float X, Y;
                    public Vec(float x, float y) { X = x; Y = y; }
                    public static Vec One => new Vec(1, 1);
                    public static Vec Scale(Vec value, float by) => value;
                    public static Vec Round(Vec value, System.MidpointRounding mode) => value;
                    public static Vec Turned(Vec value, Quat by) => value;
                    public static Vec Pair(float x, float y) => default;
                    public static Vec operator -(Vec value) => value;
                    public static Vec MakeUnit(Vec value) => value;
                    public static Vec operator +(Vec left, Vec right) => left;
                }
                public struct Quat { public float W; }
                public struct Wide { public float this[int index] => 0; }
            }
            """;
        const string Expected = """
            using Old;
            using New;
            using System;
            using System.Runtime.CompilerServices;

            namespace TestNs
            {
                class Usage
                {
                    string Run(Vec a, Quat q, int i)
                    {
                        var size = Unsafe.SizeOf<Vec>();
                        var unit = a.NearEquals(Vec.One);
                        var angles = q.Angles;
                        var other = q.Angles;
                        var along = Vec.Scale(a.Unit(), 2.0f);
                        // A member the rule names needs less
                        var alongOne = Vec.Scale(Vec.One, 2.0f) + Vec.Scale(Vec.MakeUnit(a), 2.0f);
                        var alongToo = Vec.Scale(a.Unit(), 2.0f);
                        var down = Vec.Round(a, MidpointRounding.ToNegativeInfinity);
                        // A method that only gives its result through out
                        var three = new Vec(3.0f, 3.0f);
                        three = new Vec(4.0f, 4.0f);
                        a = Vec.Turned(a, q);
                        a = -a;
                        var plus = a;
                        var ratio = Vec.Pair(a.X / a.X, a.Y / a.Y);
                        // A value the expression names twice is computed once
                        var ratioOnce = ((a, Vec.MakeUnit(a)) is var (left, right) ? Vec.Pair(left.X / right.X, left.Y / right.Y) : default);
                        a = a with { X = 2.0f };
                        var (x, y) = a.Parts;
                        (x, y) = a.Parts;
                        var same = new Vec(2.0f, 2.0f);
                        var first = a.X;
                        a.Y = first;
                        var any = a.AsWide()[i];
                        // No member has an index that is not a constant
                        a[i] = first;
                        return $"{a.ToString("F2", null)} {a}";
                    }
                }
            }
            """;

        var migration = new TypeMigration()
            .Type("Old.Vec", "New.Vec")
            .Type("Old.Quat", "New.Quat")
            .ReturningTwinsOnly()
            .MemberToExpression("Old.Vec", "Size", "Unsafe.SizeOf<Vec>()", "System.Runtime.CompilerServices")
            .MemberToExpression("Old.Vec", "IsUnit", "{0}.NearEquals(Vec.One)")
            .CallToExpression("Old.Vec", "FromRotation", ["Old.Quat"], "{0}.Angles")
            .CallToExpression("Old.Vec", "Along", ["Old.Vec", "float"], "Vec.Scale({0}, {1})", ["One", "MakeUnit"])
            .CallToExpression("Old.Vec", "Along", ["Old.Vec", "float"], "Vec.Scale({0}.Unit(), {1})")
            .CallToExpression("Old.Vec", "Down", ["Old.Vec"], "Vec.Round({0}, MidpointRounding.ToNegativeInfinity)", import: "System")
            .CallToExpression("Old.Vec", "FromNumber", ["float"], "new Vec({0}, {0})")
            .RefCallToAssignment("Old.Quat", "Turn", "Vec.Turned({1}, {0})")
            .InPlaceToExpression("Old.Vec", "Flip", "-{0}")
            .OperatorToExpression("Old.Vec", "op_UnaryPlus", "{0}")
            .OperatorToExpression("Old.Vec", "op_Division", "Vec.Pair({0}.X / {1}.X, {0}.Y / {1}.Y)")
            .SetterToAssignment("Old.Vec", "Half", "{0} with { X = {1} }")
            .OutsToDeconstruction("Old.Vec", "Split", ["Old.Vec"], "{0}.Parts")
            .ConstructorToExpression("Old.Vec", ["float"], "new Vec({0}, {0})")
            .IndexerToMembers("Old.Vec", ["X", "Y"], "{0}.AsWide()[{1}]")
            .FormatToCall("Old.Vec", "ToString");
        var result = await ApplyAsync(Usage + Environment.NewLine + OldLibrary, MigrateTypes("Migrate the types", migration));

        var usage = result[..result.IndexOf("namespace Old", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
        // But the write through an index that is no constant: the new type has no indexer
        AssertCompiles(Expected.Replace("a[i] = first;", "") + Environment.NewLine + NewLibrary);
    }

    [Fact]
    public async Task MigrateTypesLeavesWhatItCannotWriteTwiceOrDeclare()
    {
        const string Usage = """
            namespace TestNs
            {
                using Old;

                class Usage
                {
                    Vec[] values = new Vec[4];
                    int index;

                    Vec Next() => values[index++];

                    void Run(Vec a, Quat p, Quat q, bool condition)
                    {
                        // The element is evaluated once
                        values[index++].Normalize();
                        // An embedded statement cannot declare a local
                        if (condition)
                            Vec.Normalize(ref a, out var unit);
                        var var = a;
                    }
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        Assert.Contains("values[index++].NormalizeSafe();", result);
        Assert.Contains("Vec.NormalizeSafe(ref a, out var unit);", result);
        Assert.Contains("var var = a;", result);
    }

    [Fact]
    public async Task MigrateTypesWritesAnInPlaceCallBackOnlyToAVariable()
    {
        const string Usage = """
            using System.Collections.Generic;
            using Old;

            namespace TestNs
            {
                class Usage
                {
                    Vec field;
                    readonly Vec direction;
                    Vec Position { get; set; }

                    Usage(Vec a)
                    {
                        direction = a;
                        direction.Normalize();
                    }

                    void Run(List<Vec> list)
                    {
                        field.Normalize();
                        // These calls change a copy: an assignment would change the property and the list
                        Position.Normalize();
                        list[0].Normalize();
                        direction.Normalize();
                    }
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        Assert.Contains("direction = a;\n            direction = Vec.NormalizeSafe(direction);", result.ReplaceLineEndings("\n"));
        Assert.Contains("field = Vec.NormalizeSafe(field);", result);
        Assert.DoesNotContain("Position = ", result);
        Assert.DoesNotContain("list[0] = ", result);
        Assert.Single(result.Split("direction = Vec.NormalizeSafe").Skip(1));
    }

    [Fact]
    public async Task MigrateTypesKeepsTheOrderAnAssignmentWouldChange()
    {
        const string Usage = """
            using System;
            using Old;

            namespace TestNs
            {
                class Usage
                {
                    Vec field;

                    void Stop() => field.Normalize();

                    void Run(Vec[] source, Vec[] target, Mat[] matrices, Vec a, int i)
                    {
                        Vec.Add(ref a, ref source[i], out target[0]);
                        Vec.Add(ref a, ref source[i], out target[i++]);
                        matrices[i] = Mat.Invert(matrices[i++]);
                        Action run = () => Vec.Add(ref a, ref a, out field);
                    }
                }
            }
            """;

        var result = (await ApplyAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()))).ReplaceLineEndings("\n");

        Assert.Contains(" target[0] = Vec.Add(a, source[i]);", result);
        // An assignment finds its target before its value, the call read its arguments first
        Assert.Contains("""
                        {
                            var result = Vec.Add(a, source[i]);
                            target[i++] = result;
                        }
            """.ReplaceLineEndings("\n"), result);
        Assert.Contains("matrices[i] = Mat4.Invert(matrices[i++], out var inverse) ? inverse : default;", result);
        // An expression body takes the assignment too
        Assert.Contains("void Stop() => field = Vec.NormalizeSafe(field);", result);
        Assert.Contains("Action run = () => field = Vec.Add(a, a);", result);
    }

    [Fact]
    public async Task MigrateTypesKeepsTheCommentsAndTheConditionalCodeOfACall()
    {
        const string Usage = """
            using Old;

            namespace TestNs
            {
                class Usage
                {
                    void Run(Vec a, Vec b, Quat p, Quat q, Quat r)
                    {
                        Vec.Add(
                            ref a, // first
                            ref b, // second
                            out var sum);
                        var turn = p // turn
                            * q;
                        var other = p
            #if NEVER
                            * r
            #endif
                            * q;
                    }
                }
            }
            """;

        var result = (await ApplyAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()))).ReplaceLineEndings("\n");

        Assert.Contains("""
                        // second
                        var sum = Vec.Add(
                            a, // first
                            b);
                        // turn
                        var turn = Quat.Concatenate(p, q);
            """.ReplaceLineEndings("\n"), result);
        Assert.Contains("* r\n", result);
    }

    [Fact]
    public async Task MigrateTypesKeepsNullChecksAndWritesThroughPointers()
    {
        const string Usage = """
            using Old;
            using static Old.Vec;

            namespace TestNs
            {
                unsafe class Usage
                {
                    bool Run(Vec a, Vec? maybe, Vec* pointer, Mat* matrix)
                    {
                        pointer->Normalize();
                        matrix->Invert();
                        var sum = Add(a, Zero);
                        return maybe == null || maybe != a;
                    }
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        Assert.Contains("*pointer = Vec.NormalizeSafe(*pointer);", result);
        Assert.Contains("Mat4.InvertSafe(*matrix, out *matrix);", result);
        // A static member named alone, through a using static
        Assert.Contains("var sum = Vec.Add(a, Vec.Zero);", result);
        // With a nullable value or null, == stays
        Assert.Contains("return maybe == null || maybe != a;", result);
    }

    [Fact]
    public async Task MigrateTypesImportsTheNamespaceOfExtensionMembers()
    {
        // Members the new type does not have are extension members, declared in the namespace of the old type
        const string NeedsExtensions = """
            namespace TestNs
            {
                class Usage
                {
                    bool Run(Old.Vec a, Old.Vec b)
                    {
                        a.Clamp();
                        return a == b;
                    }
                }
            }
            """;
        const string NeedsNone = """
            namespace TestNs
            {
                class Usage
                {
                    Old.Vec Run(Old.Vec a, Old.Vec b) => Old.Vec.Add(a, b);
                }
            }
            """;

        var withExtensions = await ApplyAsync(NeedsExtensions + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));
        var without = await ApplyAsync(NeedsNone + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        Assert.Contains("using Old;", withExtensions);
        Assert.Contains("return a.NearEquals(b);", withExtensions);
        Assert.Contains("New.Vec Run(New.Vec a, New.Vec b) => New.Vec.Add(a, b);", without);
        Assert.DoesNotContain("using Old;", without);
    }

    [Fact]
    public async Task AFileThatNamesNoTypeStillGetsTheUsingOfAnExtensionMember()
    {
        const string Usage = """
            namespace TestNs
            {
                class Usage { void Run(Holder holder) { holder.Value.Clamp(); } }
            }
            """;
        const string Holder = """
            namespace TestNs
            {
                class Holder { public Old.Vec Value; }
            }
            """;

        var result = await ApplyAsync(Usage, Holder + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        Assert.StartsWith("using Old;", result);
        Assert.Contains("holder.Value.Clamp();", result);
    }

    [Fact]
    public async Task AnAddedUsingGoesWhereEveryConfigurationOfTheFileGetsIt()
    {
        const string Usage = """
            namespace TestNs
            {
                class Usage { Old.Vec Run(Old.Vec a) { a.Clamp(); return a; } }
            }
            """;
        async Task<string> Start(string start, string end = "")
        {
            var result = await ApplyAsync(start + Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary + end, MigrateTypes("Migrate the types", MathMigration()));
            return result[..result.IndexOf("namespace TestNs", StringComparison.Ordinal)].ReplaceLineEndings("\n");
        }

        // No using yet: after the header of the file, not above it
        Assert.Equal("// Header\n\nusing New;\nusing Old;\n\n", await Start("// Header\n\n"));
        // The documentation of the first declaration stays with it
        Assert.Equal("using New;\nusing Old;\n\n/// <summary>Documented.</summary>\n", await Start("/// <summary>Documented.</summary>\n"));
        // The using of an alias gives no other name
        Assert.Equal("using Number = New;\nusing New;\nusing Old;\n\n", await Start("using Number = New;\n\n"));
        // The last using is under #if: before the block
        Assert.Equal("using System;\nusing New;\nusing Old;\n#if true\nusing System.Text;\n#endif\n\n", await Start("using System;\n#if true\nusing System.Text;\n#endif\n\n"));
        // Every using is under #if: after the block
        Assert.Equal("#if true\nusing System;\n#endif\nusing New;\nusing Old;\n\n", await Start("#if true\nusing System;\n#endif\n\n"));
        // The whole file is under #if: in the block, after the other usings
        Assert.Equal("#if true\nusing System;\nusing New;\nusing Old;\n\n", await Start("#if true\nusing System;\n\n", Environment.NewLine + "#endif" + Environment.NewLine));
    }

    [Fact]
    public async Task MigrateTypesRenamesTheTypesNamedInDocumentation()
    {
        const string Usage = """
            using Old;

            namespace TestNs
            {
                class Usage
                {
                    /// <summary>Takes a <see cref="Vec"/> and an <see cref="Old.Mat"/>.</summary>
                    void Run(Vec a, Mat m) { }
                }
            }
            """;
        const string Expected = """
            using Old;
            using New;

            namespace TestNs
            {
                class Usage
                {
                    /// <summary>Takes a <see cref="Vec"/> and an <see cref="New.Mat4"/>.</summary>
                    void Run(Vec a, Mat4 m) { }
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + OldMathLibrary + Environment.NewLine + NewMathLibrary, MigrateTypes("Migrate the types", MathMigration()));

        var usage = result[..result.IndexOf("namespace Old", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
        AssertCompiles(Expected + Environment.NewLine + NewMathLibrary);
    }

    [Fact]
    public async Task MathTypesToSystemNumericsKeepsWhatStrideMathDid()
    {
        const string Usage = """
            using Stride.Core.Mathematics;

            class Usage
            {
                string Run(Vector3 a, Vector3 b, Quaternion p, Quaternion q, Matrix m)
                {
                    a.Normalize();
                    Vector3.Add(ref a, ref b, out var sum);
                    var rotation = p * q;
                    Matrix.RotationX(1.0f, out var x);
                    Matrix.Invert(ref x, out var inverted);
                    Vector3.TransformCoordinate(ref a, ref m, out var moved);
                    var identity = m.IsIdentity || Matrix.LayoutIsRowMajor;
                    var bytes = Vector3.SizeInBytes;
                    m = Matrix.Invert(x) * Matrix.Translation(a);
                    m.Up = m.TranslationVector;
                    var plane = new Plane(a, b);
                    // A normal that a call gives is computed once
                    plane = new Plane(a, Next());
                    q = Quaternion.RotationAxis(a, 1.0f);
                    Quaternion.RotationAxis(ref b, 2.0f, out p);
                    q = Quaternion.RotationAxis(Vector3.UnitY, 1.0f);
                    q = Quaternion.RotationAxis(Vector3.Normalize(b), 1.0f);
                    m = Matrix.RotationAxis(a, 1.0f) * Matrix.Reflection(plane);
                    var floor = Vector3.Floor(a);
                    q.Rotate(ref a);
                    q = Quaternion.RotationX(1.0f);
                    Plane.Normalize(1.0f, 2.0f, 3.0f, 4.0f, out plane);
                    m = Matrix.Zero;
                    m = Matrix.PerspectiveFovRH(1.0f, 1.5f, 0.1f, 100.0f);
                    Matrix.PerspectiveOffCenterLH(-1.0f, 1.0f, -1.0f, 1.0f, 0.1f, 100.0f, out m);
                    Quaternion.RotationYawPitchRoll(ref q, out var yaw, out var pitch, out var roll);
                    var angles = q.YawPitchRoll;
                    a = q.Axis;
                    var turn = q.Angle;
                    q = Quaternion.One;
                    m.Orthogonalize();
                    m = Matrix.AffineTransformation(1.0f, q, a);
                    m = m / m;
                    a = m.ScaleVector;
                    m.ScaleVector = a;
                    plane.Negate();
                    plane = Plane.Multiply(plane, 2.0f);
                    a.Pow(2.0f);
                    var near = Vector3.NearEqual(a, b, a);
                    var same = a == b || m[6] > 0;
                    return $"{a} {(Vector2)b}";
                }

                Vector3 Next() => default;
            }
            """;
        // The members of Stride.Core.Mathematics this code uses, as they were
        const string StrideMath = """
            namespace Stride.Core.Mathematics
            {
                public struct Vector2 { public float X, Y; }
                public struct Vector3
                {
                    public float X, Y, Z;
                    public static readonly int SizeInBytes = 12;
                    public static readonly Vector3 UnitY;
                    public static Vector3 Normalize(Vector3 value) => value;
                    public static Vector3 Floor(Vector3 value) => value;
                    public void Pow(float exponent) { }
                    public static bool NearEqual(Vector3 left, Vector3 right, Vector3 epsilon) => true;
                    public void Normalize() { }
                    public static void Add(ref Vector3 left, ref Vector3 right, out Vector3 result) { result = left; }
                    public static void TransformCoordinate(ref readonly Vector3 coordinate, ref readonly Matrix transform, out Vector3 result) { result = coordinate; }
                    public static Vector3 TransformCoordinate(Vector3 coordinate, Matrix transform) => coordinate;
                    public static explicit operator Vector2(Vector3 value) => default;
                    public static bool operator ==(Vector3 left, Vector3 right) => true;
                    public static bool operator !=(Vector3 left, Vector3 right) => false;
                    public override bool Equals(object other) => true;
                    public override int GetHashCode() => 0;
                }
                public struct Quaternion
                {
                    public static Quaternion operator *(Quaternion left, Quaternion right) => left;
                    public static Quaternion RotationAxis(Vector3 axis, float angle) => default;
                    public static void RotationAxis(ref readonly Vector3 axis, float angle, out Quaternion result) { result = default; }
                    public static Quaternion RotationX(float angle) => default;
                    public static readonly Quaternion One;
                    public Vector3 YawPitchRoll => default;
                    public float Angle => 0;
                    public Vector3 Axis => default;
                    public static void RotationYawPitchRoll(ref readonly Quaternion rotation, out float yaw, out float pitch, out float roll) { yaw = pitch = roll = 0; }
                    public readonly void Rotate(ref Vector3 vector) { }
                }
                public struct Matrix
                {
                    public static Matrix RotationAxis(Vector3 axis, float angle) => default;
                    public static Matrix Reflection(Plane plane) => default;
                    public const bool LayoutIsRowMajor = false;
                    public static readonly Matrix Zero;
                    public void Orthogonalize() { }
                    public static Matrix AffineTransformation(float scaling, Quaternion rotation, Vector3 translation) => default;
                    public static Matrix operator /(Matrix left, Matrix right) => left;
                    public Vector3 ScaleVector { get; set; }
                    public static Matrix PerspectiveFovRH(float fov, float aspect, float znear, float zfar) => default;
                    public static Matrix PerspectiveOffCenterLH(float left, float right, float bottom, float top, float znear, float zfar) => default;
                    public static void PerspectiveOffCenterLH(float left, float right, float bottom, float top, float znear, float zfar, out Matrix result) { result = default; }
                    public bool IsIdentity => true;
                    public static void RotationX(float angle, out Matrix result) { result = default; }
                    public static Matrix Invert(Matrix value) => value;
                    public static void Invert(ref Matrix value, out Matrix result) { result = value; }
                    public static Matrix Translation(Vector3 value) => default;
                    public static Matrix operator *(Matrix left, Matrix right) => left;
                    public Vector3 TranslationVector { get; set; }
                    public Vector3 Up { get; set; }
                    public float this[int index] { get => 0; set { } }
                }
                public struct Plane
                {
                    public Plane(Vector3 point, Vector3 normal) { }
                    public static void Normalize(float normalX, float normalY, float normalZ, float planeD, out Plane result) { result = default; }
                    public void Negate() { }
                    public static Plane Multiply(Plane value, float scale) => value;
                }
            }
            """;
        const string Expected = """
            using Stride.Core.Mathematics;
            using System;
            using System.Numerics;
            using System.Runtime.CompilerServices;

            class Usage
            {
                string Run(Vector3 a, Vector3 b, Quaternion p, Quaternion q, Matrix4x4 m)
                {
                    a = Vector3.NormalizeSafe(a);
                    var sum = Vector3.Add(a, b);
                    var rotation = Quaternion.Concatenate(p, q);
                    var x = Matrix4x4.CreateRotationX(1.0f);
                    Matrix4x4.InvertSafe(x, out var inverted);
                    var moved = Vector4.Transform(a, m).PerspectiveDivide();
                    var identity = m.NearEquals(Matrix4x4.Identity) || true;
                    var bytes = Unsafe.SizeOf<Vector3>();
                    m = (Matrix4x4.Invert(x, out var inverse) ? inverse : default) * Matrix4x4.CreateTranslation(a);
                    m.SetUp(m.Translation);
                    var plane = new Plane(b, -Vector3.Dot(b, a));
                    // A normal that a call gives is computed once
                    plane = ((a, Next()) is var (point, normal) ? new Plane(normal, -Vector3.Dot(normal, point)) : default);
                    q = Quaternion.CreateFromAxisAngle(Vector3.NormalizeSafe(a), 1.0f);
                    p = Quaternion.CreateFromAxisAngle(Vector3.NormalizeSafe(b), 2.0f);
                    q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.0f);
                    q = Quaternion.CreateFromAxisAngle(Vector3.NormalizeSafe(b), 1.0f);
                    m = Matrix4x4.CreateFromAxisAngle(a, 1.0f) * Matrix4x4.CreateReflection(plane);
                    var floor = Vector3.Round(a, MidpointRounding.ToNegativeInfinity);
                    a = Vector3.Transform(a, q);
                    q = Quaternion.CreateRotationX(1.0f);
                    plane = Plane.Normalize(new Plane(1.0f, 2.0f, 3.0f, 4.0f));
                    m = default(Matrix4x4);
                    m = Matrix4x4.CreatePerspectiveFieldOfView(1.0f, 1.5f, 0.1f, 100.0f);
                    m = Matrix4x4.CreatePerspectiveOffCenterLeftHanded(-1.0f, 1.0f, -1.0f, 1.0f, 0.1f, 100.0f);
                    var (yaw, pitch, roll) = q.GetYawPitchRoll();
                    var angles = q.GetYawPitchRoll();
                    a = q.GetAxis();
                    var turn = q.GetAngle();
                    q = new Quaternion(1, 1, 1, 1);
                    m = Matrix4x4.Orthogonalize(m);
                    m = Matrix4x4.CreateAffineTransformation(1.0f, q, a);
                    m = Matrix4x4.Create(m.X / m.X, m.Y / m.Y, m.Z / m.Z, m.W / m.W);
                    a = new Vector3(m.M11, m.M22, m.M33);
                    m = m with { M11 = a.X, M22 = a.Y, M33 = a.Z };
                    plane = -plane;
                    plane = plane * 2.0f;
                    a = Vector3.Pow(a, 2.0f);
                    var near = a.NearEquals(b, a);
                    var same = a.NearEquals(b) || m[1, 2] > 0;
                    return $"{a} {b.AsVector2()}";
                }

                Vector3 Next() => default;
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideMath, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    [Fact]
    public async Task MathTypesToSystemNumericsWritesOutWhatStrideMathNoLongerHas()
    {
        const string Usage = """
            using Stride.Core.Mathematics;

            class Usage
            {
                void Run(Vector3[] points, Vector4 v, Quaternion q, Matrix m, int half)
                {
                    Vector3.TransformCoordinate(points, ref m, points);
                    // Only one array is made
                    Vector3.TransformCoordinate(Load(), ref m, points);
                    var a = v.XYZ() + 1;
                    a -= 0.5f;
                    a = q * (a + v.XYZ());
                    m = m / half;
                    m /= half + 1;
                    a = Vector3.SmoothStep(a, points[0], 0.5f);
                    Matrix.Transformation(ref a, ref q, ref a, out m);
                }

                Vector3[] Load() => null;
            }
            """;
        const string StrideMath = """
            namespace Stride.Core.Mathematics
            {
                public struct Vector3
                {
                    public static void TransformCoordinate(Vector3[] source, ref readonly Matrix transform, Vector3[] destination) { }
                    public static Vector3 SmoothStep(Vector3 start, Vector3 end, float amount) => start;
                    public static Vector3 operator +(Vector3 left, Vector3 right) => left;
                    public static Vector3 operator +(Vector3 value, float scalar) => value;
                    public static Vector3 operator -(Vector3 value, float scalar) => value;
                }
                public struct Vector4 { }
                public struct Quaternion
                {
                    public static Vector3 operator *(Quaternion left, Vector3 right) => right;
                }
                public struct Matrix
                {
                    public static Matrix operator /(Matrix left, float right) => left;
                    public static void Transformation(ref readonly Vector3 scaling, ref readonly Quaternion rotation, ref readonly Vector3 translation, out Matrix result) { result = default; }
                }
                public static class VectorExtensions
                {
                    public static Vector3 XYZ(this Vector4 vector) => default;
                }
            }
            """;
        const string Expected = """
            using Stride.Core.Mathematics;
            using System.Numerics;

            class Usage
            {
                void Run(Vector3[] points, Vector4 v, Quaternion q, Matrix4x4 m, int half)
                {
                    for (int i = 0; i < points.Length; i++)
                        points[i] = Vector4.Transform(points[i], m).PerspectiveDivide();
                    // Only one array is made
                    {
                        var source = Load();
                        for (int i = 0; i < source.Length; i++)
                            points[i] = Vector4.Transform(source[i], m).PerspectiveDivide();
                    }
                    var a = v.XYZ() + new Vector3(1);
                    a = a - new Vector3(0.5f);
                    a = Vector3.Transform(a + v.XYZ(), q);
                    m = m * (1f / half);
                    m = m * (1f / (half + 1));
                    a = Vector3.Lerp(a, points[0], MathUtil.SmoothStep(0.5f));
                    m = Matrix4x4.CreateTransformation(a, q, a);
                }

                Vector3[] Load() => null;
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideMath, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    [Fact]
    public async Task MathTypesToSystemNumericsGivesTheDoubleVectorsTheFormsOfTheVectors()
    {
        const string Usage = """
            using Stride.Core.Mathematics;

            class Usage
            {
                bool Run(Double3 a, Double3 b, Matrix m)
                {
                    Double3.Transform(ref a, ref m, out Double3 moved);
                    Double3.Transform(ref a, ref m, out Double4 projected);
                    projected = Double3.Transform(moved, m);
                    Double3.Add(ref a, ref b, out var sum);
                    a.Normalize();
                    var unit = Double3.Normalize(b);
                    a = Double3.Modulate(a, unit);
                    a.Pow(2.0);
                    return Double3.NearEqual(ref a, ref b, ref sum);
                }
            }
            """;
        const string StrideMath = """
            namespace Stride.Core.Mathematics
            {
                public struct Matrix { }
                public struct Double4 { }
                public struct Double3
                {
                    public double X, Y, Z;
                    public static void Transform(ref readonly Double3 vector, ref readonly Matrix transform, out Double3 result) { result = vector; }
                    public static void Transform(ref readonly Double3 vector, ref readonly Matrix transform, out Double4 result) { result = default; }
                    public static Double4 Transform(Double3 vector, Matrix transform) => default;
                    public static Double3 Add(Double3 left, Double3 right) => left;
                    public static void Add(ref readonly Double3 left, ref readonly Double3 right, out Double3 result) { result = left; }
                    public void Normalize() { }
                    public static Double3 Normalize(Double3 value) => value;
                    public static Double3 Modulate(Double3 left, Double3 right) => left;
                    public void Pow(double exponent) { }
                    public static bool NearEqual(ref readonly Double3 left, ref readonly Double3 right, ref readonly Double3 epsilon) => true;
                }
            }
            """;
        const string Expected = """
            using Stride.Core.Mathematics;
            using System.Numerics;

            class Usage
            {
                bool Run(Double3 a, Double3 b, Matrix4x4 m)
                {
                    Double3 moved = Double3.Transform(a, m);
                    Double4 projected = Double4.Transform(a, m);
                    projected = Double4.Transform(moved, m);
                    var sum = Double3.Add(a, b);
                    a = Double3.NormalizeSafe(a);
                    var unit = Double3.NormalizeSafe(b);
                    a = Double3.Multiply(a, unit);
                    a = Double3.Pow(a, 2.0);
                    return a.NearEquals(b, sum);
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideMath, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    [Fact]
    public async Task MathTypesToSystemNumericsGivesTheIntegerAndHalfVectorsTheFormsOfTheVectors()
    {
        const string Usage = """
            using System;
            using Stride.Core.Mathematics;

            class Usage
            {
                bool Run(Int3 a, Int3 b, Vector3 v, Half3 h, Half3 k)
                {
                    Int3.Round(in v, out a);
                    Int3.Round(v, out var up, MidpointRounding.AwayFromZero);
                    Int3.Add(ref a, ref b, out var sum);
                    a = Int3.Modulate(a, sum);
                    Int3.Modulate(ref a, ref b, out sum);
                    a.Pow(2);
                    return Half3.Equals(ref h, ref k) || !Half3.Equals(in k, in h);
                }
            }
            """;
        const string StrideMath = """
            namespace Stride.Core.Mathematics
            {
                public struct Vector3 { }
                public struct Int3
                {
                    public int X, Y, Z;
                    public static void Round(in Vector3 value, out Int3 result, System.MidpointRounding rounding = default) { result = default; }
                    public static Int3 Round(in Vector3 value, System.MidpointRounding rounding = default) => default;
                    public static Int3 Add(Int3 left, Int3 right) => left;
                    public static void Add(ref readonly Int3 left, ref readonly Int3 right, out Int3 result) { result = left; }
                    public static Int3 Modulate(Int3 left, Int3 right) => left;
                    public static void Modulate(ref readonly Int3 left, ref readonly Int3 right, out Int3 result) { result = left; }
                    public void Pow(int exponent) { }
                }
                public struct Half3
                {
                    public static bool Equals(ref readonly Half3 value1, ref readonly Half3 value2) => true;
                    public bool Equals(Half3 other) => true;
                }
            }
            """;
        const string Expected = """
            using System;
            using Stride.Core.Mathematics;
            using System.Numerics;

            class Usage
            {
                bool Run(Int3 a, Int3 b, Vector3 v, Half3 h, Half3 k)
                {
                    a = Int3.Round(v);
                    var up = Int3.Round(v, MidpointRounding.AwayFromZero);
                    var sum = Int3.Add(a, b);
                    a = Int3.Multiply(a, sum);
                    sum = Int3.Multiply(a, b);
                    a = Int3.Pow(a, 2);
                    return h.Equals(k) || !k.Equals(h);
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideMath, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    private const string StrideHalf = """
        namespace Stride.Core.Mathematics
        {
            public struct Half
            {
                public const int MantissaBits = 11;
                public static readonly float Epsilon = 0.0004887581f;
                public static readonly float MaxValue = 65504f;
                public static readonly Half Zero;
                public Half(float value) { }
                public ushort RawValue { get; set; }
                public static float[] ConvertToFloat(Half[] values) => null;
                public static explicit operator Half(float value) => default;
                public static implicit operator float(Half value) => 0;
                public static bool Equals(ref readonly Half value1, ref readonly Half value2) => true;
                public static bool operator ==(Half left, Half right) => true;
                public static bool operator !=(Half left, Half right) => false;
                public override bool Equals(object other) => true;
                public override int GetHashCode() => 0;
            }
            public struct Half2
            {
                public Half2(Half x, Half y) { }
                public Half2(float x, float y) { }
            }
        }
        """;

    [Fact]
    public async Task MathTypesToSystemNumericsReplacesHalfByTheHalfOfDotNet()
    {
        const string Usage = """
            using Stride.Core.Mathematics;

            class Usage
            {
                float Run(Half h, float f, Half[] halves)
                {
                    var half = new Half(f + 1.0f);
                    half = new Half { RawValue = 15360 };
                    float single = h;
                    single += half * 2.0f + Twice(h);
                    ushort bits = h.RawValue;
                    h.RawValue = bits;
                    var floats = Half.ConvertToFloat(halves);
                    if (Half.Equals(ref h, ref half) || f > Half.MaxValue || h == Half.Zero || f < Half.Zero)
                        return Half.Epsilon + Half.MantissaBits;
                    return (float)h + (f > 0 ? h : half);
                }

                float Twice(float value) => value * 2.0f;
            }
            """;
        const string Expected = """
            using Stride.Core.Mathematics;
            using System;

            class Usage
            {
                float Run(Half h, float f, Half[] halves)
                {
                    var half = (Half)(f + 1.0f);
                    half = BitConverter.UInt16BitsToHalf(15360);
                    float single = (float)h;
                    single += (float)half * 2.0f + Twice((float)h);
                    ushort bits = BitConverter.HalfToUInt16Bits(h);
                    h = BitConverter.UInt16BitsToHalf(bits);
                    var floats = Array.ConvertAll(halves, x => (float)x);
                    if (h.Equals(half) || f > 65504f || h == Half.Zero || f < (float)Half.Zero)
                        return 0.0004887581f + 11;
                    return (float)h + (float)(f > 0 ? h : half);
                }

                float Twice(float value) => value * 2.0f;
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideHalf, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    [Fact]
    public async Task MathTypesToSystemNumericsKeepsTheFloatsOfACallThatAlsoTakesHalves()
    {
        // System.Half converts from a byte by itself, and so from a small constant: with it, these calls would not choose
        const string Usage = """
            using Stride.Core.Mathematics;

            class Usage
            {
                Half2 Run(byte b, int i, Half h)
                {
                    var whole = new Half2(1, -2);
                    var bytes = new Half2(b, b);
                    var mixed = new Half2(1.5f, i);
                    return new Half2(h, h);
                }
            }
            """;
        const string Expected = """
            using Stride.Core.Mathematics;
            using System;

            class Usage
            {
                Half2 Run(byte b, int i, Half h)
                {
                    var whole = new Half2(1f, -2f);
                    var bytes = new Half2((float)b, (float)b);
                    var mixed = new Half2(1.5f, i);
                    return new Half2(h, h);
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideHalf, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    [Fact]
    public async Task MathTypesToSystemNumericsKeepsAnAliasOfHalfOnTheHalfOfDotNet()
    {
        // The alias a file needed while System and Stride.Core.Mathematics both had a type of this name
        const string Usage = """
            using System;
            using Stride.Core.Mathematics;
            using Half = Stride.Core.Mathematics.Half;

            class Usage
            {
                float Run(Half h) => MathF.Abs(h);
            }
            """;
        const string Expected = """
            using System;
            using Stride.Core.Mathematics;
            using Half = System.Half;

            class Usage
            {
                float Run(Half h) => MathF.Abs((float)h);
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideHalf, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    [Fact]
    public async Task MathTypesToSystemNumericsKeepsTheToleranceOfDoubleVectorComparisons()
    {
        const string Usage = """
            using Stride.Core.Mathematics;

            class Usage
            {
                bool Run(Double3 a, Double3 b)
                {
                    var sum = a;
                    return a == b || a != sum || a.Equals(b);
                }
            }
            """;
        const string StrideMath = """
            namespace Stride.Core.Mathematics
            {
                public struct Double3
                {
                    public double X, Y, Z;
                    public static bool operator ==(Double3 left, Double3 right) => true;
                    public static bool operator !=(Double3 left, Double3 right) => false;
                    public bool Equals(Double3 other) => true;
                    public override bool Equals(object other) => true;
                    public override int GetHashCode() => 0;
                }
            }
            """;
        const string Expected = """
            using Stride.Core.Mathematics;

            class Usage
            {
                bool Run(Double3 a, Double3 b)
                {
                    var sum = a;
                    return a.NearEquals(b) || !a.NearEquals(sum) || a.NearEquals(b);
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideMath, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    [Fact]
    public async Task MathTypesToSystemNumericsKeepsTheToleranceOfBoundingComparisonsAndUpdatesTheirCalls()
    {
        const string Usage = """
            using Stride.Core.Mathematics;

            class Usage
            {
                bool Run(BoundingBox a, BoundingBox b, Matrix world, Vector3 point, Ray ray, RectangleF area)
                {
                    BoundingBox.Merge(ref a, ref b, out var merged);
                    BoundingBox.Transform(ref merged, ref world, out merged);
                    CollisionHelper.ClosestPointBoxPoint(ref merged, ref point, out Vector3 closest);
                    area.Contains(ref area, out bool inside);
                    // Whether there is a hit is the result, so the distance stays an out parameter
                    if (a.Intersects(ref ray, out float distance) || inside)
                        return CollisionHelper.DistanceBoxPoint(ref a, ref closest) < distance;
                    return a == b || a != merged;
                }
            }
            """;
        const string StrideMath = """
            namespace Stride.Core.Mathematics
            {
                public struct Vector3 { }
                public struct Matrix { }
                public struct Ray { }
                public struct RectangleF
                {
                    public void Contains(ref readonly RectangleF value, out bool result) { result = true; }
                }
                public static class CollisionHelper
                {
                    public static void ClosestPointBoxPoint(ref readonly BoundingBox box, ref readonly Vector3 point, out Vector3 result) { result = point; }
                    // As Stride 4.1 had it, before ref readonly
                    public static float DistanceBoxPoint(ref BoundingBox box, ref Vector3 point) => 0;
                }
                public struct BoundingBox
                {
                    public static void Transform(ref readonly BoundingBox value, ref readonly Matrix transform, out BoundingBox result) { result = value; }
                    public bool Intersects(ref readonly Ray ray, out float distance) { distance = 0; return true; }
                    public static BoundingBox Merge(BoundingBox value1, BoundingBox value2) => value1;
                    public static void Merge(ref readonly BoundingBox value1, ref readonly BoundingBox value2, out BoundingBox result) { result = value1; }
                    public static bool operator ==(BoundingBox left, BoundingBox right) => true;
                    public static bool operator !=(BoundingBox left, BoundingBox right) => false;
                    public override bool Equals(object other) => true;
                    public override int GetHashCode() => 0;
                }
            }
            """;
        const string Expected = """
            using Stride.Core.Mathematics;
            using System.Numerics;

            class Usage
            {
                bool Run(BoundingBox a, BoundingBox b, Matrix4x4 world, Vector3 point, Ray ray, RectangleF area)
                {
                    var merged = BoundingBox.Merge(a, b);
                    merged = BoundingBox.Transform(merged, world);
                    Vector3 closest = CollisionHelper.ClosestPointBoxPoint(merged, point);
                    bool inside = area.Contains(area);
                    // Whether there is a hit is the result, so the distance stays an out parameter
                    if (a.Intersects(ray, out float distance) || inside)
                        return CollisionHelper.DistanceBoxPoint(a, closest) < distance;
                    return a.NearEquals(b) || !a.NearEquals(merged);
                }
            }
            """;

        var result = await ApplyAsync(Usage + Environment.NewLine + StrideMath, MathTypesToSystemNumerics());

        var usage = result[..result.IndexOf("namespace Stride.Core.Mathematics", StringComparison.Ordinal)].TrimEnd();
        Assert.Equal(Expected.ReplaceLineEndings(), usage.ReplaceLineEndings());
    }

    [Fact]
    public async Task BoundingTypesAndColorsReturnTheirResultInCodeThatUsesSystemNumerics()
    {
        const string Usage = """
            using System.Numerics;
            using Stride.Core.Mathematics;

            class Usage
            {
                Color4 color;

                bool Run(BoundingBox a, BoundingBox b, Matrix4x4 world, Vector3 point, Ray ray)
                {
                    Color4.Lerp(ref color, ref color, 0.5f, out color);
                    BoundingBox.Merge(ref a, ref b, out var merged);
                    BoundingBox.Transform(ref merged, ref world, out merged);
                    CollisionHelper.ClosestPointBoxPoint(ref merged, ref point, out Vector3 closest);
                    return a.Intersects(ref ray, out float distance) && a == b && closest == point;
                }
            }
            """;
        const string StrideMath = """
            namespace Stride.Core.Mathematics
            {
                public struct Ray { }
                public struct Color4
                {
                    public static Color4 Lerp(Color4 start, Color4 end, float amount) => start;
                    public static void Lerp(ref readonly Color4 start, ref readonly Color4 end, float amount, out Color4 result) { result = start; }
                }
                public static class CollisionHelper
                {
                    public static void ClosestPointBoxPoint(ref readonly BoundingBox box, ref readonly System.Numerics.Vector3 point, out System.Numerics.Vector3 result) { result = point; }
                }
                public struct BoundingBox
                {
                    public static void Merge(ref readonly BoundingBox value1, ref readonly BoundingBox value2, out BoundingBox result) { result = value1; }
                    public static void Transform(ref readonly BoundingBox value, ref readonly System.Numerics.Matrix4x4 transform, out BoundingBox result) { result = value; }
                    public bool Intersects(ref readonly Ray ray, out float distance) { distance = 0; return true; }
                    public static bool operator ==(BoundingBox left, BoundingBox right) => true;
                    public static bool operator !=(BoundingBox left, BoundingBox right) => false;
                    public override bool Equals(object value) => true;
                    public override int GetHashCode() => 0;
                }
            }
            """;
        const string Expected = """
            using System.Numerics;
            using Stride.Core.Mathematics;

            class Usage
            {
                Color4 color;

                bool Run(BoundingBox a, BoundingBox b, Matrix4x4 world, Vector3 point, Ray ray)
                {
                    color = Color4.Lerp(color, color, 0.5f);
                    var merged = BoundingBox.Merge(a, b);
                    merged = BoundingBox.Transform(merged, world);
                    Vector3 closest = CollisionHelper.ClosestPointBoxPoint(merged, point);
                    return a.Intersects(ray, out float distance) && a == b && closest == point;
                }
            }
            """;

        var library = Environment.NewLine + StrideMath;
        Assert.Equal(Expected + library, await ApplyAsync(Usage + library, BoundingTypesAndColorsReturnTheirResult()), ignoreLineEndingDifferences: true);

        // A project that still has the vectors of Stride is left to the step that replaces them
        library += Environment.NewLine + "namespace Stride.Core.Mathematics { public struct Vector3 { } }";
        Assert.Equal(Usage + library, await ApplyAsync(Usage + library, BoundingTypesAndColorsReturnTheirResult()), ignoreLineEndingDifferences: true);
    }
}
