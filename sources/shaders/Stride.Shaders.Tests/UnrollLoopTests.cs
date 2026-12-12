// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using Silk.NET.SPIRV;
using Silk.NET.SPIRV.Cross;
using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Tools;
using LoopControlMask = Stride.Shaders.Spirv.Specification.LoopControlMask;
using Spv = Stride.Shaders.Spirv.Tools.Spv;
using Op = Stride.Shaders.Spirv.Specification.Op;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// <c>[unroll]</c> loops bounded by a cbuffer value, which FXC unrolls only when it can find a bound: the length of the array the
/// loop reads, or the count of <c>[unroll(n)]</c>.
/// </summary>
public class UnrollLoopTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-unroll");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    // The loop of VL.Fuse's Worley noise: the minimum of a function over a static const array, as many elements as a cbuffer value
    private const string ClosestLoop = """
        float2 offset = Offsets[i];
        float2 d = offset + frac(sin(cell + offset) * 43758.5453) - local;
        float dd = dot(d, d);
        if (dd < best)
        {
            best = dd;
            bestOffset = offset;
        }
        """;

    public static TheoryData<string, string> Loops => new()
    {
        { "[unroll]", $"for (int i = 0; i < Count; i++) {{ {ClosestLoop} }}" },
        { "[unroll(9)]", $"for (int i = 0; i < Count; i++) {{ {ClosestLoop} }}" },
        { "[unroll(9)]", $"int i = 0; while (i < Count) {{ {ClosestLoop} i++; }}" },
    };

    [Theory]
    [MemberData(nameof(Loops))]
    public void DynamicBoundCompilesWithFxc(string attribute, string loop)
    {
        // The attribute goes on the loop statement, after the declaration of i of a while
        var split = loop.StartsWith("int i = 0; ") ? "int i = 0; ".Length : 0;
        Write("UnrollDynamicBound", $$"""
            shader UnrollDynamicBound
            {
                cbuffer PerDraw
                {
                    stage int Count;
                }

                static const float2 Offsets[9] = {
                    float2(-1, 1), float2(0, 1), float2(1, 1),
                    float2(-1, 0), float2(0, 0), float2(1, 0),
                    float2(-1, -1), float2(0, -1), float2(1, -1),
                };

                stream float2 TexCoord : TEXCOORD0;
                stream float4 ColorTarget : SV_Target0;

                float Closest(float2 p)
                {
                    float2 cell = floor(p);
                    float2 local = p - cell;
                    float best = 8;
                    float2 bestOffset = float2(0, 0);
                    {{loop[..split]}}
                    {{attribute}}
                    {{loop[split..]}}
                    return best + bestOffset.x;
                }

                void PSMain()
                {
                    streams.ColorTarget = float4(Closest(streams.TexCoord * 10), 0.0, 0.0, 1.0);
                }
            };
            """);

        var (ok, log, bytecode) = Mix("UnrollDynamicBound");
        Assert.True(ok, log);

        // The count reaches SPIR-V as the most iterations of the loop
        var words = MemoryMarshal.Cast<byte, uint>(bytecode).ToArray();
        var loopControls = LoopControls(words);
        var expected = attribute == "[unroll(9)]"
            ? (LoopControlMask.Unroll | LoopControlMask.MaxIterations, (uint?)9)
            : (LoopControlMask.Unroll, null);
        Assert.Equal([expected], loopControls);
        var validation = Spv.ValidateBinary(bytecode);
        Assert.True(validation.IsValid, validation.Output);

        SpirvCrossSupport.SkipUnlessAvailable();
        FxcSupport.SkipUnlessAvailable();
        var legalized = SpirvTools.LegalizeForHlsl(words);
        var translator = new SpirvTranslator(legalized.AsMemory());
        var entryPoint = translator.GetEntryPoints().Single(x => x.ExecutionModel == ExecutionModel.Fragment);
        var hlsl = translator.Translate(Backend.Hlsl, entryPoint);

        // SPIRV-Cross writes [unroll] without the count: a counter in the loop condition ends the loop after 9 iterations
        if (attribute == "[unroll(9)]")
            Assert.Contains(" < 9)", hlsl);

        var errors = FxcSupport.Compile(hlsl, "ps_5_0", entryPoint.TranslatedName);
        Assert.True(errors is null, errors + Environment.NewLine + hlsl);
    }

    [Theory]
    [InlineData("[unroll(0)]", "unroll(0)")]
    [InlineData("[unroll(-2)]", "unroll(-2)")]
    [InlineData("[unroll(Count)]", "unroll(Count)")]
    [InlineData("[unroll(2, 3)]", "unroll(2, 3)")]
    public void InvalidCountIsReported(string attribute, string text)
    {
        Write("UnrollInvalidCount", $$"""
            shader UnrollInvalidCount
            {
                cbuffer PerDraw
                {
                    stage int Count;
                }

                stream float4 ColorTarget : SV_Target0;

                void PSMain()
                {
                    float sum = 0;
                    {{attribute}}
                    for (int i = 0; i < Count; i++)
                        sum += i;
                    streams.ColorTarget = sum;
                }
            };
            """);

        var (ok, log, _) = Mix("UnrollInvalidCount");
        Assert.False(ok);
        Assert.Contains($"UnrollInvalidCount.sdsl(13,", log);
        Assert.Contains($"SDSL0318: [{text}]: the count of [unroll] is the most iterations of the loop", log);
    }

    [Theory]
    [InlineData("[unroll(N)]")]
    [InlineData("[unroll(2 + 1)]")]
    [InlineData("[unroll(3u)]")]
    public void ConstantCountIsAccepted(string attribute)
    {
        Write("UnrollConstantCount", $$"""
            shader UnrollConstantCount
            {
                cbuffer PerDraw
                {
                    stage int Count;
                }

                static const int N = 3;

                stream float4 ColorTarget : SV_Target0;

                void PSMain()
                {
                    float sum = 0;
                    {{attribute}}
                    for (int i = 0; i < Count; i++)
                        sum += i;
                    streams.ColorTarget = sum;
                }
            };
            """);

        var (ok, log, bytecode) = Mix("UnrollConstantCount");
        Assert.True(ok, log);
        Assert.Equal([(LoopControlMask.Unroll | LoopControlMask.MaxIterations, (uint?)3)], LoopControls(MemoryMarshal.Cast<byte, uint>(bytecode).ToArray()));
    }

    // The loop control of each OpLoopMerge, and its MaxIterations count
    private static List<(LoopControlMask Control, uint? MaxIterations)> LoopControls(uint[] words)
    {
        var result = new List<(LoopControlMask, uint?)>();
        for (var w = 5; w < words.Length; w += (int)(words[w] >> 16))
        {
            if ((Op)(words[w] & 0xFFFF) != Op.OpLoopMerge)
                continue;
            var control = (LoopControlMask)words[w + 3];
            result.Add((control, control.HasFlag(LoopControlMask.MaxIterations) ? words[w + 4] : null));
        }
        return result;
    }

    private void Write(string name, string code) => File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);

    private (bool Ok, string Log, byte[] Bytecode) Mix(string shaderName)
    {
        var log = new LoggerResult();
        var loader = new ShaderLoader(sourceDir.FullName) { Log = log };
        bool ok;
        byte[] bytecode = [];
        try
        {
            ok = new ShaderMixer(loader).MergeSDSL(new ShaderClassSource(shaderName), new ShaderMixer.Options(ResourcesRegisterSeparate: true), log, out var mixed, out _, out _, out _);
            bytecode = mixed.ToArray();
        }
        catch (InvalidOperationException)
        {
            ok = false;
        }
        return (ok && !log.HasErrors, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)), bytecode);
    }
}
