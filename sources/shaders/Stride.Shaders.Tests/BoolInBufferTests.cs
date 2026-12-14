// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Tools;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A bool in a cbuffer or a structured buffer, also in a struct or an array, is stored as a 32-bit uint, as in HLSL.
/// The values are checked by the ComputeTests <c>CSBoolStructuredBuffer</c> and <c>CSBoolCBufferStruct</c>, and the RenderTest <c>CBufferBools</c>.
/// </summary>
public class BoolInBufferTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-bool-buffer");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private const string Structs = """
        struct Item { float3 Position; bool Fill; };
        struct Flags { uint Count; bool Enabled[2]; };
        struct Outer { float Weight; Item Inner; };
        """;

    // A typed buffer reads and writes texels in a format, and no format holds a bool
    [Theory]
    [InlineData("Buffer<bool> Values;", "(7,5): SDSL0320: Buffer<bool>: a typed buffer can't hold a bool, as its elements are read and written in a texel format, and none holds a bool. Write Buffer<uint> instead, with 1 for true and 0 for false, and compare the value with 0 where you read it.")]
    [InlineData("RWBuffer<bool4> Values;", "(7,5): SDSL0320: RWBuffer<bool4>: a typed buffer can't hold a bool, as its elements are read and written in a texel format, and none holds a bool. Write RWBuffer<uint4> instead,")]
    public void BoolInATypedBufferHasCode(string declaration, string expected)
    {
        Write("BoolInTypedBuffer", $$"""
            shader BoolInTypedBuffer
            {
                {{Structs.Replace("\n", "\n    ")}}

                {{declaration}}
            };
            """);
        var message = Assert.Throws<InvalidOperationException>(() => new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL").LoadExternalBuffer("BoolInTypedBuffer", [], out _, out _, out _)).Message;
        Assert.True(message.Contains($"BoolInTypedBuffer.sdsl{expected}"), message);
    }

    // Every place a bool is stored as a uint, and the places it stays a bool (static, local), with the copies between them
    [Theory]
    // VL.BMFont's enabledBuffer, the repro of the issue
    [InlineData("StructuredBuffer<bool> Enabled;", "Enabled[0]")]
    [InlineData("RWStructuredBuffer<bool2> Enabled;", "Enabled[0].y")]
    // VL.Voxelizer's VoxelPos3
    [InlineData("RWStructuredBuffer<Item> Voxels; bool Read() { Voxels[1].Fill = true; Voxels[2] = Voxels[0]; return Voxels[0].Fill; }", "Read()")]
    [InlineData("StructuredBuffer<Flags> Values;", "Values[0].Enabled[1]")]
    [InlineData("StructuredBuffer<Outer> Values;", "Values[0].Inner.Fill")]
    [InlineData("StructuredBuffer<Outer> Values; static Outer Saved; bool Read() { Saved = Values[0]; Item item = Values[1].Inner; return Saved.Inner.Fill && item.Fill; }", "Read()")]
    [InlineData("rgroup PerDispatch { stage StructuredBuffer<Item> Values; }", "Values[0].Fill")]
    [InlineData("Item Value;", "Value.Fill")]
    [InlineData("Outer Values[2];", "Values[1].Inner.Fill")]
    [InlineData("cbuffer PerDraw { stage Item Value; stage float Scale; }", "Value.Fill")]
    [InlineData("cbuffer PerDraw { stage Flags Value; stage uint Count; stage bool Single; }", "Value.Enabled[Count] && Single")]
    [InlineData("bool Enabled;", "Enabled")]
    [InlineData("bool2 Enabled;", "all(Enabled)")]
    [InlineData("bool Enabled[4];", "Enabled[2]")]
    [InlineData("bool2 Enabled[2];", "Enabled[1].x")]
    // uint and bool, in the same storage
    [InlineData("StructuredBuffer<uint> Counts; StructuredBuffer<bool> Enabled; cbuffer PerDraw { stage uint Count; stage bool Single; }", "Enabled[Counts[Count]] && Single")]
    public void BoolInBufferGivesValidSpirv(string declaration, string read)
    {
        Write("BoolInBuffer", $$"""
            shader BoolInBuffer
            {
                {{Structs.Replace("\n", "\n    ")}}

                stream float4 ColorTarget : SV_Target0;

                {{declaration}}

                void PSMain()
                {
                    streams.ColorTarget = {{read}} ? float4(1, 0, 0, 1) : float4(0, 0, 0, 1);
                }
            };
            """);

        // The options of each platform (EffectCompiler.GetMixerOptions), as structured buffers get another layout on Direct3D 12 and Vulkan
        foreach (var (options, vulkan) in new[]
        {
            (new ShaderMixer.Options(ResourcesRegisterSeparate: true), false),
            (new ShaderMixer.Options(ResourcesRegisterSeparate: false, StripGoogleUserType: true, Direct3DStructuredBufferLayout: true), true),
        })
        {
            var shaderMixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"));
            var log = new LoggerResult();
            Assert.True(shaderMixer.MergeSDSL(new ShaderClassSource("BoolInBuffer"), options, log, out var bytecode, out _, out _, out _),
                string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
            var validation = Spv.ValidateBinary(bytecode.ToArray(), targetVulkan: vulkan);
            Assert.True(validation.IsValid, validation.ToString());
            if (!vulkan)
                SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(bytecode));
        }
    }

    // The default of a bool vector is an IntN, the type of its key (Effect.UpdateValueBindingKey)
    [Fact]
    public void BoolCBufferDefaultsAreKeyValues()
    {
        Write("BoolCBufferDefaults", """
            shader BoolCBufferDefaults
            {
                stream float4 ColorTarget : SV_Target0;

                bool On = true;
                bool Off = false;
                bool2 Pair = bool2(true, false);

                void PSMain()
                {
                    streams.ColorTarget = On && !Off && Pair.x ? float4(1, 0, 0, 1) : float4(0, 0, 0, 1);
                }
            };
            """);
        var shaderMixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"));
        var log = new LoggerResult();
        Assert.True(shaderMixer.MergeSDSL(new ShaderClassSource("BoolCBufferDefaults"), new ShaderMixer.Options(true), log, out _, out var reflection, out _, out _),
            string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
        var members = reflection.ConstantBuffers.SelectMany(c => c.Members).ToDictionary(m => m.RawName, m => m.DefaultValue);
        Assert.Equal(true, members["On"]);
        Assert.Equal(false, members["Off"]);
        Assert.Equal(new Int2(1, 0), members["Pair"]);
    }

    private void Write(string name, string code)
        => File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);
}
