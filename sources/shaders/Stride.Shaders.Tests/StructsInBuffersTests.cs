// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D.Compilers;
using Silk.NET.Direct3D11;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Graphics;
using Stride.Shaders.Compiler;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Tools;
using Backend = Silk.NET.SPIRV.Cross.Backend;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Structs in cbuffers and structured buffers compile on every API: the SPIR-V of each API passes spirv-val with Vulkan's rules, and
/// the effect compiler builds it for Direct3D 11 (FXC, whose cbuffer offsets it compares with ours), Direct3D 12 (spirv_to_dxil) and Vulkan,
/// and SPIRV-Cross translates the Vulkan SPIR-V to Metal (MSL), as MoltenVK does. A structured buffer has the same element stride on
/// every API, as Direct3D lays it out.
/// </summary>
public class StructsInBuffersTests : IDisposable
{
    // The application cache outlives the test run: a fresh shader name per run keeps it from what an earlier run left
    private readonly string shaderName = $"StructsInBuffers{Guid.NewGuid():N}";
    private readonly DirectoryInfo sourceDir;
    private readonly FileSystemProvider sourceProvider;
    private readonly EffectCompiler compiler;

    public StructsInBuffersTests()
    {
        sourceDir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"structs-src-{Guid.NewGuid():N}"));
        sourceProvider = new FileSystemProvider($"/structstest-{Guid.NewGuid():N}", AppContext.BaseDirectory);
        compiler = new EffectCompiler(sourceProvider);
        compiler.SourceDirectories.Add(sourceDir.Name);
        compiler.SourceDirectories.Add("assets/Stride/SDSL");
    }

    public void Dispose()
    {
        compiler.Dispose();
        sourceProvider.Dispose();
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    // A struct with no matrix and no array ends where its last member ends, as FXC and DXC place it: the next member goes into its free space
    [Theory]
    [InlineData("uint a; uint b; uint c;", "Value=0 Value.a=0 Value.b=4 Value.c=8 After=12", 16)]
    [InlineData("float3 a; float3 b;", "Value=0 Value.a=0 Value.b=16 After=28", 32)]
    public void MemberAfterAStructGoesIntoItsFreeSpace(string members, string offsets, int size)
    {
        foreach (var (_, reflection, _) in Compile($$"""
            struct S { {{members}} };
            cbuffer C { S Value; float After; };
            RWStructuredBuffer<float> Results;
            """, """
            S copy = Value;
            Results[0] = (float)copy.b + After;
            """))
        {
            var cbuffer = reflection.ConstantBuffers.Single(x => x.Name == "C");
            Assert.Equal(offsets, string.Join(' ', cbuffer.Members.SelectMany(m => Offsets(m.RawName, m.Offset, m.Type))));
            Assert.Equal(size, cbuffer.Size);
        }
    }

    // Each buffer has the struct in its own layout: the cbuffer one, and Direct3D's tight layout in the structured buffer on every API, so
    // the same CPU data reads the same
    [Fact]
    public void StructInACBufferAndAStructuredBuffer()
    {
        AssertStrides($"{shaderName}.Copies=24 {shaderName}.Items=24 {shaderName}.Results=4", Compile("""
            struct S { float3 a; float3 b; };
            cbuffer C { S Value; float After; };
            StructuredBuffer<S> Items;
            RWStructuredBuffer<S> Copies;
            RWStructuredBuffer<float> Results;
            """, """
            S fromCBuffer = Value;
            S fromBuffer = Items[0];
            Copies[0] = fromCBuffer;
            Copies[1] = fromBuffer;
            Results[0] = Value.b.x + Items[1].b.y + After;
            """));
    }

    // std430 rounds a struct up to its alignment and an array element up to its stride: the Direct3D 11 SPIR-V, which keeps std430,
    // places the member after them after that space
    [Fact]
    public void NestedStructsInAStructuredBuffer()
    {
        AssertStrides($"{shaderName}.AllVectors=28 {shaderName}.Outers=20 {shaderName}.Results=4", Compile("""
            struct Inner { float3 X; };
            struct Outer { uint A; Inner I; uint B; };
            struct Vectors { float3 V[2]; float W; };
            StructuredBuffer<Outer> Outers;
            RWStructuredBuffer<Vectors> AllVectors;
            RWStructuredBuffer<float> Results;
            """, """
            Outer outer = Outers[0];
            Vectors vectors = AllVectors[0];
            AllVectors[1] = vectors;
            Results[0] = outer.I.X.y + (float)outer.B + vectors.V[1].z + vectors.W;
            """));
    }

    // An array of structs in a struct: each element at the tight size of its struct, whose members are at offsets that std430 and Metal
    // don't align them to (a float3 at 4, a float2 at 4)
    [Fact]
    public void ArrayOfStructsInAStructInAStructuredBuffer()
    {
        AssertStrides($"{shaderName}.Groups=56 {shaderName}.Holders=32 {shaderName}.Results=4", Compile("""
            struct Item { float3 P; };
            struct Holder { uint A; Item Items[2]; float W; };
            struct Pair { float2 V[2]; float S; };
            struct Group { uint A; Pair Pairs[2]; float3 T; };
            StructuredBuffer<Holder> Holders;
            RWStructuredBuffer<Group> Groups;
            RWStructuredBuffer<float> Results;
            """, """
            Holder holder = Holders[0];
            Group group = Groups[0];
            Groups[1] = group;
            Results[0] = holder.Items[1].P.y + holder.W + group.Pairs[1].V[1].x + group.Pairs[1].S + group.T.z + (float)(holder.A + group.A);
            """));
    }

    static void AssertStrides(string expected, IEnumerable<(GraphicsPlatform Platform, EffectReflection Reflection, string? Strides)> results)
    {
        foreach (var (platform, _, strides) in results)
        {
            if (strides != null)
                Assert.Equal($"{platform}: {expected}", $"{platform}: {strides}");
        }
    }

    // Compiles a compute shader with these declarations and this code for each API: the SPIR-V of the mixer with the options of the API
    // must pass spirv-val, and the effect compiler must build the effect. Returns the reflection and the element strides the API reads the
    // structured buffers at (none for Direct3D 11 without FXC).
    private IEnumerable<(GraphicsPlatform Platform, EffectReflection Reflection, string? Strides)> Compile(string declarations, string code)
    {
        var shaderPath = Path.Combine(sourceDir.FullName, $"{shaderName}.sdsl");
        File.WriteAllText(shaderPath, $$"""
            shader {{shaderName}} : ComputeShaderBase
            {
                {{declarations.Replace("\n", "\n    ")}}

                override void Compute()
                {
                    {{code.Replace("\n", "\n        ")}}
                }
            };
            """);
        compiler.UrlToFilePath[$"{sourceDir.Name}/{shaderName}.sdsl"] = shaderPath;

        foreach (var platform in new[] { GraphicsPlatform.Direct3D11, GraphicsPlatform.Direct3D12, GraphicsPlatform.Vulkan })
        {
            var shaderMixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"));
            var log = new LoggerResult();
            Assert.True(shaderMixer.MergeSDSL(new ShaderClassSource(shaderName), EffectCompiler.GetMixerOptions(platform), log, out var bytecode, out var reflection, out _, out _),
                string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
            var spirv = bytecode.ToArray();
            var validation = Spv.ValidateBinary(spirv, targetVulkan: true);
            Assert.True(validation.IsValid, $"{platform}: {validation}");

            // MoltenVK translates the Vulkan SPIR-V to MSL; SPIRV-Cross throws when MSL can't place a member at its offset
            if (platform == GraphicsPlatform.Vulkan && SpirvCrossSupport.Available)
            {
                var translator = new SpirvTranslator(MemoryMarshal.Cast<byte, uint>(spirv).ToArray().AsMemory());
                translator.Translate(Backend.Msl, translator.GetEntryPoints(Backend.Msl).Single());
            }

            if (platform == GraphicsPlatform.Vulkan || OperatingSystem.IsWindows())
            {
                var parameters = new CompilerParameters { EffectParameters = EffectCompilerParameters.Default with { Platform = platform } };
                var result = compiler.Compile(new ShaderClassSource(shaderName), parameters).Bytecode.WaitForResult();
                Assert.False(result.CompilationLog.HasErrors, $"{platform}: " + string.Join(Environment.NewLine, result.CompilationLog.Messages.Select(m => m.Text)));
                reflection = result.Bytecode!.Reflection;
            }

            // Direct3D 11 reads the structured buffers as FXC packs the HLSL, which has no offsets: not at the ArrayStride of the SPIR-V
            string? strides = TightStructuredBufferTests.ElementStrides(spirv);
            if (platform == GraphicsPlatform.Direct3D11)
            {
                strides = null;
                if (OperatingSystem.IsWindows())
                {
                    var translator = new SpirvTranslator(SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(spirv)).AsMemory());
                    var entryPoint = translator.GetEntryPoints(Backend.Hlsl).Single();
                    // SPIRV-Cross names the buffer Shader.Items Shader_Items
                    strides = FxcStructuredBufferStrides(translator.Translate(Backend.Hlsl, entryPoint), entryPoint.TranslatedName).Replace($"{shaderName}_", $"{shaderName}.");
                }
            }

            yield return (platform, reflection!, strides);
        }
    }

    // The element stride FXC reflects for each structured buffer of this HLSL, as "name=stride" in the order of the names
    static unsafe string FxcStructuredBufferStrides(string source, string entryPoint)
    {
        var hlsl = Encoding.ASCII.GetBytes(source);
        var d3dCompiler = D3DCompiler.GetApi();
        ComPtr<ID3D10Blob> code = default;
        ComPtr<ID3D10Blob> errors = default;
        try
        {
            HResult hr = d3dCompiler.Compile(in hlsl[0], (nuint)hlsl.Length, "StructsInBuffers.hlsl", null, ref Unsafe.NullRef<ID3DInclude>(), entryPoint, "cs_5_0", 0, 0, ref code, ref errors);
            Assert.True(hr.IsSuccess, errors.Handle != null ? SilkMarshal.PtrToString((nint)errors.GetBufferPointer()) : $"FXC failed: 0x{(uint)hr.Value:X8}");
            SilkMarshal.ThrowHResult(d3dCompiler.Reflect(code.GetBufferPointer(), code.GetBufferSize(), out ComPtr<ID3D11ShaderReflection> reflection));
            using (reflection)
            {
                ShaderDesc shaderDesc = default;
                SilkMarshal.ThrowHResult(reflection.GetDesc(ref shaderDesc));
                var strides = new List<string>();
                for (uint i = 0; i < shaderDesc.BoundResources; i++)
                {
                    ShaderInputBindDesc binding = default;
                    SilkMarshal.ThrowHResult(reflection.GetResourceBindingDesc(i, ref binding));
                    // A structured buffer's NumSamples is its stride
                    if (binding.Type is D3DShaderInputType.D3DSitStructured or D3DShaderInputType.D3DSitUavRwstructured)
                        strides.Add($"{SilkMarshal.PtrToString((nint)binding.Name)}={binding.NumSamples}");
                }
                return string.Join(' ', strides.Order());
            }
        }
        finally
        {
            code.Dispose();
            errors.Dispose();
        }
    }

    static IEnumerable<string> Offsets(string name, int offset, EffectTypeDescription type)
    {
        yield return $"{name}={offset}";
        foreach (var member in type.Members ?? [])
        {
            foreach (var memberOffset in Offsets($"{name}.{member.Name}", member.Offset, member.Type))
                yield return memberOffset;
        }
    }
}
