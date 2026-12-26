// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Running;
using Stride.Core.Diagnostics;
using Stride.Core.Storage;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Parsing;
using Stride.Shaders.Spirv.Building;

namespace Stride.Shaders.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}

[MemoryDiagnoser]
[RankColumn]
[HideColumns(Column.Error, Column.StdDev, Column.Median)]
public class SDSLParserBenchmarks
{
    // Exact SDSL shader benchmarked in:
    // https://www.stride3d.net/blog/investigating-spirv-for-the-shader-system-part-3/
    private const string BlogPostShader = """
        namespace MyNameSpace
        {
            shader Parent
            {
                struct MyStruct
                {
                    int a;
                };

                stream int a;

                stage abstract void DoSomething();

                void Method()
                {
                    int a = 0;
                    float4 buffer = float4(1,3, float2(1,2));
                    float4x4 a = float4x4(
                        float4(1,2,3,4),
                        float4(1,2,3,4),
                        float4(1,2,3,4),
                        float4(1,2,3,4)
                    );
                    for(;;)
                    {
                        if(i == 5)
                        {
                            Print(i);
                        }
                    }
                    int b = (a - 10 / 3 ) * 32 +( streams.color.Normalize() + 2);
                    if(a == 2)
                    {

                    }
                }
            };
        }
        """;

    private string _code = string.Empty;

    [Params("BlogPostShader", "BRDFMicrofacet", "ShadowMapFilterPcf")]
    public string ShaderName { get; set; } = "BlogPostShader";

    [GlobalSetup]
    public void Setup()
    {
        _code = ShaderName switch
        {
            "BlogPostShader" => BlogPostShader,
            "BRDFMicrofacet" => LoadShader("sources/engine/Stride.Rendering/Rendering/BRDF/BRDFMicrofacet.sdsl"),
            "ShadowMapFilterPcf" => LoadShader("sources/engine/Stride.Rendering/Rendering/Shadows/ShadowMapFilterPcf.sdsl"),
            _ => throw new InvalidOperationException($"Unknown shader: {ShaderName}")
        };

        // Sanity-check both parsers before benchmarking
        var r1 = SDSLParser.ParseLegacy(_code);
        var r2 = SDSLParser.ParseParlot(_code);
        if (r1.Errors.Count > 0 || r1.AST is null)
            throw new InvalidOperationException($"Custom parser failed on {ShaderName}: {string.Join("; ", r1.Errors)}");
        if (r2.Errors.Count > 0 || r2.AST is null)
            throw new InvalidOperationException($"ParlotSourceGenerated failed on {ShaderName}: {string.Join("; ", r2.Errors)}");
    }

    internal static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Stride.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate Stride repository root.");
    }

    private static string LoadShader(string relativePath)
    {
        var fullPath = Path.Combine(FindRepoRoot(), relativePath);
        return MonoGamePreProcessor.OpenAndRun(fullPath, []);
    }

    [Benchmark(Baseline = true)]
    public ParseResult CustomParser() => SDSLParser.ParseLegacy(_code);

    [Benchmark]
    public ParseResult ParlotSourceGenerated() => SDSLParser.ParseParlot(_code);
}

/// <summary>
/// End-to-end cold shader compilation benchmarks (preprocessing + parsing + SDSL->SPIR-V + effect mixing + spirv-opt)
/// comparing <see cref="SDSLParser.UseParlot"/> = false vs true.
/// </summary>
[MemoryDiagnoser]
[RankColumn]
[HideColumns(Column.Error, Column.StdDev, Column.Median)]
public class ShaderCompileEndToEndBenchmarks
{
    private Dictionary<string, (string Path, string Code, ObjectId Hash)> _shaderFiles = [];
    private ShaderMixinSource _spriteEffect = null!;
    private ShaderMixinSource _sssBlurEffect = null!;

    [Params("BRDFMicrofacet_SDSLC", "ShadowMapFilterPcf_SDSLC", "SpriteSDF_MergeAndOpt", "SSSBlur_MergeAndOpt")]
    public string Scenario { get; set; } = "BRDFMicrofacet_SDSLC";

    [GlobalSetup]
    public void Setup()
    {
        var root = SDSLParserBenchmarks.FindRepoRoot();
        string[] roots =
        [
            Path.Combine(root, "sources/engine/Stride.Graphics"),
            Path.Combine(root, "sources/engine/Stride.Rendering"),
            Path.Combine(root, "sources/engine/Stride.Engine"),
        ];

        _shaderFiles = new Dictionary<string, (string, string, ObjectId)>(StringComparer.Ordinal);
        foreach (var r in roots)
        {
            foreach (var file in Directory.EnumerateFiles(r, "*.sdsl", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                    file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                    continue;
                var name = Path.GetFileNameWithoutExtension(file);
                if (_shaderFiles.ContainsKey(name))
                    continue;
                var bytes = File.ReadAllBytes(file);
                using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8);
                _shaderFiles[name] = (file, reader.ReadToEnd(), ObjectId.FromBytes(bytes));
            }
        }

        _spriteEffect = new ShaderMixinSource
        {
            Mixins =
            {
                new ShaderClassSource("SpriteSignedDistanceFieldFontShader"),
            },
            Macros =
            {
                new ShaderMacro("STRIDE_GRAPHICS_API_VULKAN", "1"),
                new ShaderMacro("STRIDE_RENDER_TARGET_COUNT", "1"),
                new ShaderMacro("STRIDE_MULTISAMPLE_COUNT", "1"),
            },
        };

        _sssBlurEffect = new ShaderMixinSource
        {
            Mixins =
            {
                new ShaderClassSource("SubsurfaceScatteringBlurShader", "true", "false", "false", "256", "25", "0"),
            },
            Macros =
            {
                new ShaderMacro("STRIDE_GRAPHICS_API_VULKAN", "1"),
                new ShaderMacro("STRIDE_RENDER_TARGET_COUNT", "1"),
                new ShaderMacro("STRIDE_MULTISAMPLE_COUNT", "1"),
            },
        };

        // Sanity-check both modes before benchmarking
        RunScenario(useParlot: false);
        RunScenario(useParlot: true);
    }

    [Benchmark(Baseline = true)]
    public int CustomParser_EndToEnd() => RunScenario(useParlot: false);

    [Benchmark]
    public int Parlot_EndToEnd() => RunScenario(useParlot: true);

    private int RunScenario(bool useParlot)
    {
        SDSLParser.UseParlot = useParlot;
        var loader = new InMemoryShaderLoader(_shaderFiles);

        return Scenario switch
        {
            "BRDFMicrofacet_SDSLC" => CompileSingle(loader, "BRDFMicrofacet"),
            "ShadowMapFilterPcf_SDSLC" => CompileSingle(loader, "ShadowMapFilterPcf"),
            "SpriteSDF_MergeAndOpt" => CompileAndOptimize(loader, _spriteEffect),
            "SSSBlur_MergeAndOpt" => CompileAndOptimize(loader, _sssBlurEffect),
            _ => throw new InvalidOperationException($"Unknown scenario: {Scenario}"),
        };
    }

    private int CompileSingle(InMemoryShaderLoader loader, string shaderName)
    {
        var (path, code, hash) = _shaderFiles[shaderName];
        var log = new LoggerResult();
        var compiler = new SDSLC(loader);
        if (!compiler.Compile(path, code, hash, [], log, out var buffer, new() { RegisterInCache = false }))
            throw new InvalidOperationException($"SDSLC failed for {shaderName}: {string.Join("; ", log.Messages.Select(m => m.Text))}");
        return buffer.Buffer.Count;
    }

    private static int CompileAndOptimize(InMemoryShaderLoader loader, ShaderMixinSource mixin)
    {
        var log = new LoggerResult();
        var mixer = new ShaderMixer(loader);
        if (!mixer.MergeSDSL(mixin, new ShaderMixer.Options(true), log, out var bytecode, out _, out _, out _))
            throw new InvalidOperationException($"MergeSDSL failed: {string.Join("; ", log.Messages.Select(m => m.Text))}");
        return bytecode.Length;
    }

    private sealed class InMemoryShaderLoader(Dictionary<string, (string Path, string Code, ObjectId Hash)> files)
        : ShaderLoaderBase(new ShaderCache())
    {
        protected override bool ExternalFileExists(string name) => files.ContainsKey(name);

        public override bool LoadExternalFileContent(string name, out string filename, out string code, out ObjectId hash)
        {
            if (files.TryGetValue(name, out var entry))
            {
                filename = entry.Path;
                code = entry.Code;
                hash = entry.Hash;
                return true;
            }
            filename = "";
            code = "";
            hash = default;
            return false;
        }
    }
}
