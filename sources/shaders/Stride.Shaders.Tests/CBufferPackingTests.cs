// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D.Compilers;
using Silk.NET.Direct3D11;
using Stride.Core.Diagnostics;
using Stride.Graphics;
using Stride.Shaders.Compiler;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Tools;
using Backend = Silk.NET.SPIRV.Cross.Backend;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A cbuffer has the same layout on every API. A member after an array goes into the free space of the array's last element, as FXC
/// and DXC place it, at the top level and in a struct; Vulkan reads these offsets with scalar block layout, which Stride requires.
/// After an array of structs, the member starts after the whole last element instead, and a struct that holds a matrix or an array of
/// scalars or vectors, at any depth, ends on a 16-byte boundary, as Metal aligns it: SPIRV-Cross can't translate HLSL's packing of
/// these cases to Metal (MoltenVK). On Direct3D 11, padding members in structs make FXC place the members so. The values are checked by the
/// ComputeTests <c>CSCBufferArrayPacking</c> and <c>CSCBufferStructArrayPacking</c>.
/// </summary>
public class CBufferPackingTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-cbuffer-packing");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private const string Structs = """
        struct Inner { uint On; float Value; };
        struct Outer { uint Id; Inner Items[2]; uint2 Mask; };
        struct Vectors { float3 V[2]; float W; };
        struct Floats { float F[2]; };
        struct Floats2 { float2 F[2]; };
        struct Floats3 { float3 F[2]; };
        struct Matrix3 { float3x3 M; };
        struct Nested { Floats F; float G; };
        struct FloatsThenX { float F[2]; float X; };
        struct Matrix2ThenX { float2x2 M; float X; };
        struct Vector3 { float3 V; };
        struct Twice { Nested N; float H; };
        struct _padding0Named { Floats _padding0; float _padding1; float _padding2; };
        """;

    // The offsets of every API, a struct member relative to its struct. The test also compares them with FXC's reflection of the same
    // members; DXC (dxc -T cs_6_0) gives the same ones, checked by hand.
    [Theory]
    [InlineData("float A[2]; float B;", "A=0 B=20")]
    [InlineData("float2 A[2]; float B;", "A=0 B=24")]
    [InlineData("float3 A[2]; float B;", "A=0 B=28")]
    [InlineData("float3x3 A[2]; float B;", "A=0 B=92")]
    [InlineData("Vectors A; float B;", "A=0 A.V=0 A.W=28 B=32")]
    [InlineData("Inner A; float B;", "A=0 A.On=0 A.Value=4 B=8")]
    // The Globals of FlareArtifactShader
    [InlineData("float2 A[8]; float3 C[8]; float B;", "A=0 C=128 B=252")]
    public void MemberAfterAnArrayIsPackedAsInHlsl(string members, string offsets)
    {
        if (OperatingSystem.IsWindows())
            Assert.Equal(offsets, FxcOffsets(Hlsl(members), "CSMain"));

        CheckOffsets(members, offsets);
    }

    // Where FXC packs these members otherwise: B=20, 24, 28 and 44 after Floats, Floats2, Floats3 and Matrix3; A.X=20 B=24 for
    // FloatsThenX; A.X=24 B=28 for Matrix2ThenX; A.G=20 B=24 for Nested; B=24 after Inner A[2] and Vector3 A[2]; A.Mask=40 B=64 for
    // Outer A. Padding members in the structs that hold such a member make FXC place the next one so on Direct3D 11.
    [Theory]
    [InlineData("Floats A; float B;", "A=0 A.F=0 B=32")]
    [InlineData("Floats2 A; float B;", "A=0 A.F=0 B=32")]
    [InlineData("Floats3 A; float B;", "A=0 A.F=0 B=32")]
    [InlineData("Matrix3 A; float B;", "A=0 A.M=0 B=48")]
    [InlineData("FloatsThenX A; float B;", "A=0 A.F=0 A.X=20 B=32")]
    [InlineData("Matrix2ThenX A; float B;", "A=0 A.M=0 A.X=24 B=32")]
    [InlineData("Nested A; float B;", "A=0 A.F=0 A.F.F=0 A.G=32 B=48")]
    [InlineData("Nested A[2]; float B;", "A=0 A.F=0 A.F.F=0 A.G=32 B=96")]
    [InlineData("Twice A; float B;", "A=0 A.N=0 A.N.F=0 A.N.F.F=0 A.N.G=32 A.H=48 B=64")]
    [InlineData("_padding0Named A; float B;", "A=0 A._padding0=0 A._padding0.F=0 A._padding1=32 A._padding2=36 B=48")]
    [InlineData("Inner A[2]; float B;", "A=0 A.On=0 A.Value=4 B=32")]
    [InlineData("Vector3 A[2]; float B;", "A=0 A.V=0 B=32")]
    [InlineData("uint C; Outer A; float B;", "C=0 A=16 A.Id=0 A.Items=16 A.Items.On=0 A.Items.Value=4 A.Mask=48 B=72")]
    public void StructsArePaddedWhereMetalNeedsIt(string members, string offsets)
        => CheckOffsets(members, offsets);

    // Compiles a cbuffer with these members for Direct3D 11 and Vulkan, compares the offsets of their reflection, and checks that FXC
    // gives the HLSL of Direct3D 11 the same offsets
    private void CheckOffsets(string members, string offsets)
    {
        foreach (var (platform, reflection, translated) in Compile(members, "Results[0] = B;"))
        {
            var cbuffer = reflection.ConstantBuffers.Single(x => x.Name == "Test");
            Assert.Equal(offsets, string.Join(' ', cbuffer.Members.SelectMany(m => Offsets(m.RawName, m.Offset, m.Type))));

            if (platform == GraphicsPlatform.Direct3D11 && translated is var (code, entryPoint) && OperatingSystem.IsWindows())
            {
                // SPIRV-Cross names the cbuffer members Test_1_A...; without the padding members, which the reflection doesn't list
                var names = offsets.Split(' ').Select(x => x[..x.IndexOf('=')]).ToHashSet();
                var fxcOffsets = FxcOffsets(code, entryPoint).Split(' ')
                    .Select(x => x.StartsWith("Test_", StringComparison.Ordinal) ? x[(x.IndexOf('_', "Test_".Length) + 1)..] : x)
                    .Where(x => names.Contains(x[..x.IndexOf('=')]));
                Assert.Equal(offsets, string.Join(' ', fxcOffsets));
            }
        }
    }

    // Whole structs with padding members on Direct3D 11, copied from the cbuffer to locals and to a function, and to and from structured
    // buffers, whose struct types leave the padding out
    [Fact]
    public void StructsWithPaddingAreCopied()
    {
        foreach (var (platform, _, translated) in Compile("uint C; Outer O; Twice T; Nested N[2]; float B;", """
            Outer outer = O;
            Outers[0] = outer;
            Outer outerBack = Outers[1];
            Twice twice = T;
            Twices[0] = twice;
            Twice twiceBack = Twices[1];
            Nested nested = N[1];
            Results[0] = outerBack.Mask.y + twiceBack.N.F.F[1] + Sum(T) + nested.G + B;
            """, """
            RWStructuredBuffer<Outer> Outers;
            RWStructuredBuffer<Twice> Twices;
            float Sum(Twice twice) { return twice.N.G + twice.H; }
            """))
        {
            if (platform == GraphicsPlatform.Direct3D11 && translated is var (code, entryPoint) && OperatingSystem.IsWindows())
                FxcOffsets(code, entryPoint);
        }
    }

    // Compiles a cbuffer with these members and this code for Direct3D 11 and Vulkan, validates the SPIR-V, and translates it as the
    // backends do: to HLSL for Direct3D 11, to MSL as MoltenVK does for Vulkan on macOS (SPIRV-Cross throws when MSL can't place a member)
    private IEnumerable<(GraphicsPlatform Platform, EffectReflection Reflection, (string Code, string EntryPoint)? Translated)> Compile(string members, string code, string declarations = "")
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "CBufferPacking.sdsl"), $$"""
            shader CBufferPacking
            {
                {{Structs.Replace("\n", "\n    ")}}

                cbuffer Test
                {
                    {{members}}
                }

                RWStructuredBuffer<float> Results;
                {{declarations.Replace("\n", "\n    ")}}

                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    {{code.Replace("\n", "\n        ")}}
                }
            };
            """);

        foreach (var platform in new[] { GraphicsPlatform.Direct3D11, GraphicsPlatform.Vulkan })
        {
            var shaderMixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"));
            var log = new LoggerResult();
            Assert.True(shaderMixer.MergeSDSL(new ShaderClassSource("CBufferPacking"), EffectCompiler.GetMixerOptions(platform), log, out var bytecode, out var reflection, out _, out _),
                string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

            var vulkan = platform == GraphicsPlatform.Vulkan;
            var words = MemoryMarshal.Cast<byte, uint>(bytecode).ToArray();
            var validation = Spv.ValidateBinary(bytecode.ToArray(), targetVulkan: vulkan);
            Assert.True(validation.IsValid, validation.ToString());

            (string, string)? translated = null;
            if (SpirvCrossSupport.Available)
            {
                var translator = new SpirvTranslator((vulkan ? words : SpirvTools.LegalizeForHlsl(words)).AsMemory());
                var backend = vulkan ? Backend.Msl : Backend.Hlsl;
                var entryPoint = translator.GetEntryPoints(backend).Single();
                translated = (translator.Translate(backend, entryPoint), entryPoint.TranslatedName);
            }
            yield return (platform, reflection, translated);
        }
    }

    static string Hlsl(string members) => $$"""
        {{Structs}}
        cbuffer Test
        {
            {{members}}
        };
        RWStructuredBuffer<float> Results;
        [numthreads(1, 1, 1)]
        void CSMain() { Results[0] = B; }
        """;

    // The offsets of FXC's reflection of the members of the cbuffer of this HLSL
    static unsafe string FxcOffsets(string source, string entryPoint)
    {
        var hlsl = Encoding.ASCII.GetBytes(source);
        var compiler = D3DCompiler.GetApi();
        ComPtr<ID3D10Blob> code = default;
        ComPtr<ID3D10Blob> errors = default;
        try
        {
            HResult hr = compiler.Compile(in hlsl[0], (nuint)hlsl.Length, "CBufferPacking.hlsl", null, ref Unsafe.NullRef<ID3DInclude>(), entryPoint, "cs_5_0", 0, 0, ref code, ref errors);
            Assert.True(hr.IsSuccess, errors.Handle != null ? SilkMarshal.PtrToString((nint)errors.GetBufferPointer()) : $"FXC failed: 0x{(uint)hr.Value:X8}");
            SilkMarshal.ThrowHResult(compiler.Reflect(code.GetBufferPointer(), code.GetBufferSize(), out ComPtr<ID3D11ShaderReflection> reflection));
            using (reflection)
            {
                ShaderDesc shaderDesc = default;
                SilkMarshal.ThrowHResult(reflection.GetDesc(ref shaderDesc));
                var offsets = new List<string>();
                for (uint i = 0; i < shaderDesc.ConstantBuffers; i++)
                {
                    var cbuffer = reflection.GetConstantBufferByIndex(i);
                    ShaderBufferDesc cbufferDesc = default;
                    SilkMarshal.ThrowHResult(cbuffer->GetDesc(ref cbufferDesc));
                    // Not the structured buffers, which FXC lists with the cbuffers
                    if ((int)cbufferDesc.Type != 0) // D3D_CT_CBUFFER
                        continue;
                    for (uint j = 0; j < cbufferDesc.Variables; j++)
                    {
                        var variable = cbuffer->GetVariableByIndex(j);
                        ShaderVariableDesc variableDesc = default;
                        SilkMarshal.ThrowHResult(variable->GetDesc(ref variableDesc));
                        var name = SilkMarshal.PtrToString((nint)variableDesc.Name)!;
                        offsets.Add($"{name}={variableDesc.StartOffset}");
                        AddMemberOffsets(offsets, name, variable->GetType());
                    }
                }
                return string.Join(' ', offsets);
            }
        }
        finally
        {
            code.Dispose();
            errors.Dispose();
        }

        static void AddMemberOffsets(List<string> offsets, string name, ID3D11ShaderReflectionType* type)
        {
            ShaderTypeDesc typeDesc = default;
            SilkMarshal.ThrowHResult(type->GetDesc(ref typeDesc));
            for (uint i = 0; i < typeDesc.Members; i++)
            {
                var member = type->GetMemberTypeByIndex(i);
                ShaderTypeDesc memberDesc = default;
                SilkMarshal.ThrowHResult(member->GetDesc(ref memberDesc));
                var memberName = $"{name}.{SilkMarshal.PtrToString((nint)type->GetMemberTypeName(i))}";
                offsets.Add($"{memberName}={memberDesc.Offset}");
                AddMemberOffsets(offsets, memberName, member);
            }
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
