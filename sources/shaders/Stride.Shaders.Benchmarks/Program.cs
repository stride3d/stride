// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;
using Stride.Shaders.Parsing;
using Stride.Shaders.Parsing.Parlot;

namespace Stride.Shaders.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--analyze")
        {
            foreach (var (ruleId, category, message) in ParlotSDSLParser.AnalyzeGrammar(isEffectFile: false))
                Console.WriteLine($"[{ruleId}] ({category}) {message}");
            return;
        }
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

        // Sanity-check all 3 parsers before benchmarking
        var r1 = SDSLParser.Parse(_code);
        var r2 = ParlotSDSLParser.Parse(_code);
        var r3 = ParlotGeneratedSDSLParser.Parse(_code);
        if (r1.Errors.Count > 0 || r1.AST is null)
            throw new InvalidOperationException($"Custom parser failed on {ShaderName}: {string.Join("; ", r1.Errors)}");
        if (r2.Errors.Count > 0 || r2.AST is null)
            throw new InvalidOperationException($"ParlotFluent failed on {ShaderName}: {string.Join("; ", r2.Errors)}");
        if (r3.Errors.Count > 0 || r3.AST is null)
            throw new InvalidOperationException($"ParlotSourceGenerated failed on {ShaderName}: {string.Join("; ", r3.Errors)}");
    }

    private static string LoadShader(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Stride.slnx")))
            dir = dir.Parent;
        if (dir is null)
            throw new DirectoryNotFoundException("Could not locate Stride repository root.");
        var fullPath = Path.Combine(dir.FullName, relativePath);
        return MonoGamePreProcessor.OpenAndRun(fullPath, []);
    }

    [Benchmark(Baseline = true)]
    public ParseResult CustomParser() => SDSLParser.Parse(_code);

    [Benchmark]
    public ParseResult ParlotFluent() => ParlotSDSLParser.Parse(_code);

    [Benchmark]
    public ParseResult ParlotSourceGenerated() => ParlotGeneratedSDSLParser.Parse(_code);
}
