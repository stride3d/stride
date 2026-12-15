// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D.Compilers;
using Silk.NET.Direct3D11;
using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Tools;
using Backend = Silk.NET.SPIRV.Cross.Backend;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A cbuffer member after an array goes into the free space of the array's last element, as FXC and DXC place it, at the top level and
/// in a struct. Vulkan's standard layout leaves that space empty after an array whose alignment is 16: such a module needs scalar block
/// layout. The values are checked by the ComputeTests <c>CSCBufferArrayPacking</c> and <c>CSCBufferStructArrayPacking</c>.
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
        struct Vector3 { float3 V; };
        """;

    // Direct3D's offsets, a struct member relative to its struct. The test compares them with FXC's reflection;
    // DXC (dxc -T cs_6_0) gives the same ones, checked by hand.
    [Theory]
    [InlineData("float A[2]; float B;", "A=0 B=20", false)]
    [InlineData("float2 A[2]; float B;", "A=0 B=24", false)]
    [InlineData("float3 A[2]; float B;", "A=0 B=28", true)]
    [InlineData("float3x3 A[2]; float B;", "A=0 B=92", true)]
    [InlineData("Inner A[2]; float B;", "A=0 A.On=0 A.Value=4 B=24", false)]
    [InlineData("Vector3 A[2]; float B;", "A=0 A.V=0 B=28", false)]
    [InlineData("uint C; Outer A; float B;", "C=0 A=16 A.Id=0 A.Items=16 A.Items.On=0 A.Items.Value=4 A.Mask=40 B=64", false)]
    [InlineData("Vectors A; float B;", "A=0 A.V=0 A.W=28 B=32", true)]
    [InlineData("Floats A; float B;", "A=0 A.F=0 B=20", false)]
    [InlineData("Inner A; float B;", "A=0 A.On=0 A.Value=4 B=8", false)]
    // The Globals of FlareArtifactShader
    [InlineData("float2 A[8]; float3 C[8]; float B;", "A=0 C=128 B=252", true)]
    public void MemberAfterAnArrayIsPackedAsInHlsl(string members, string expectedOffsets, bool needsScalarLayout)
    {
        if (OperatingSystem.IsWindows())
            Assert.Equal(expectedOffsets, FxcOffsets(members));

        File.WriteAllText(Path.Combine(sourceDir.FullName, "CBufferPacking.sdsl"), $$"""
            shader CBufferPacking
            {
                {{Structs.Replace("\n", "\n    ")}}

                cbuffer Test
                {
                    {{members}}
                }

                RWStructuredBuffer<float> Results;

                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    Results[0] = B;
                }
            };
            """);

        // The options of each platform (EffectCompiler.GetMixerOptions)
        foreach (var (options, vulkan) in new[]
        {
            (new ShaderMixer.Options(ResourcesRegisterSeparate: true), false),
            (new ShaderMixer.Options(ResourcesRegisterSeparate: false, StripGoogleUserType: true, Direct3DStructuredBufferLayout: true), true),
        })
        {
            var shaderMixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"));
            var log = new LoggerResult();
            Assert.True(shaderMixer.MergeSDSL(new ShaderClassSource("CBufferPacking"), options, log, out var bytecode, out var reflection, out _, out _),
                string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

            var cbuffer = reflection.ConstantBuffers.Single(x => x.Name == "Test");
            Assert.Equal(expectedOffsets, string.Join(' ', cbuffer.Members.SelectMany(m => Offsets(m.RawName, m.Offset, m.Type))));

            // Marked for scalar block layout exactly when Vulkan's standard layout rejects the offsets
            var words = MemoryMarshal.Cast<byte, uint>(bytecode).ToArray();
            Assert.Equal(needsScalarLayout ? "Test" : null, SpirvTools.ScalarLayoutBuffers(words));
            var standardLayout = SpirvTools.Validate(words, SpirvTools.TargetEnv.Vulkan_1_4, SpirvTools.ValidatorOptions.RelaxBlockLayout | SpirvTools.ValidatorOptions.UniformBufferStandardLayout);
            Assert.True((standardLayout != null) == needsScalarLayout, standardLayout ?? "The standard layout accepts the offsets");
            var validation = Spv.ValidateBinary(bytecode.ToArray(), targetVulkan: vulkan);
            Assert.True(validation.IsValid, validation.ToString());

            // SPIRV-Cross writes the offsets: packoffset at the top level, HLSL packing in a struct
            if (!vulkan && SpirvCrossSupport.Available)
            {
                var translator = new SpirvTranslator(SpirvTools.LegalizeForHlsl(words).AsMemory());
                translator.Translate(Backend.Hlsl, translator.GetEntryPoints().Single());
            }
        }
    }

    static unsafe string FxcOffsets(string members)
    {
        var hlsl = Encoding.ASCII.GetBytes($$"""
            {{Structs}}
            cbuffer Test
            {
                {{members}}
            };
            RWStructuredBuffer<float> Results;
            [numthreads(1, 1, 1)]
            void CSMain() { Results[0] = B; }
            """);
        var compiler = D3DCompiler.GetApi();
        ComPtr<ID3D10Blob> code = default;
        ComPtr<ID3D10Blob> errors = default;
        try
        {
            HResult hr = compiler.Compile(in hlsl[0], (nuint)hlsl.Length, "CBufferPacking.hlsl", null, ref Unsafe.NullRef<ID3DInclude>(), "CSMain", "cs_5_0", 0, 0, ref code, ref errors);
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
                    if (SilkMarshal.PtrToString((nint)cbufferDesc.Name) != "Test")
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
