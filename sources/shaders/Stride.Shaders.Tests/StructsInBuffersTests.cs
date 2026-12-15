// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Graphics;
using Stride.Shaders.Compiler;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Tools;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Structs in cbuffers and structured buffers compile on every API: the SPIR-V of each API passes spirv-val with Vulkan's rules, and
/// the effect compiler builds it for Direct3D 11 (FXC, whose cbuffer offsets it compares with ours), Direct3D 12 (spirv_to_dxil) and Vulkan.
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

    // Each buffer has the struct in its own layout: the cbuffer one, and in the structured buffer std430 on Direct3D 11 (FXC packs that
    // HLSL itself) or Direct3D's tight layout on the APIs that read the SPIR-V
    [Fact]
    public void StructInACBufferAndAStructuredBuffer()
    {
        var strides = Compile("""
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
            """).Select(x => $"{x.Platform}: {x.Strides}");

        Assert.Equal(
            [
                $"Direct3D11: {shaderName}.Copies=32 {shaderName}.Items=32 {shaderName}.Results=4",
                $"Direct3D12: {shaderName}.Copies=24 {shaderName}.Items=24 {shaderName}.Results=4",
                $"Vulkan: {shaderName}.Copies=24 {shaderName}.Items=24 {shaderName}.Results=4",
            ], strides);
    }

    // std430 rounds a struct up to its alignment and an array element up to its stride: a struct after them starts after that space
    [Fact]
    public void NestedStructsInAStructuredBuffer()
    {
        var strides = Compile("""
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
            """).Select(x => $"{x.Platform}: {x.Strides}");

        Assert.Equal(
            [
                $"Direct3D11: {shaderName}.AllVectors=48 {shaderName}.Outers=48 {shaderName}.Results=4",
                $"Direct3D12: {shaderName}.AllVectors=28 {shaderName}.Outers=20 {shaderName}.Results=4",
                $"Vulkan: {shaderName}.AllVectors=28 {shaderName}.Outers=20 {shaderName}.Results=4",
            ], strides);
    }

    // Compiles a compute shader with these declarations and this code for each API: the SPIR-V of the mixer with the options of the API
    // must pass spirv-val, and the effect compiler must build the effect. Returns the reflection and the element strides of the structured buffers.
    private IEnumerable<(GraphicsPlatform Platform, EffectReflection Reflection, string Strides)> Compile(string declarations, string code)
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

            if (platform == GraphicsPlatform.Vulkan || OperatingSystem.IsWindows())
            {
                var parameters = new CompilerParameters { EffectParameters = EffectCompilerParameters.Default with { Platform = platform } };
                var result = compiler.Compile(new ShaderClassSource(shaderName), parameters).Bytecode.WaitForResult();
                Assert.False(result.CompilationLog.HasErrors, $"{platform}: " + string.Join(Environment.NewLine, result.CompilationLog.Messages.Select(m => m.Text)));
                reflection = result.Bytecode!.Reflection;
            }

            yield return (platform, reflection!, TightStructuredBufferTests.ElementStrides(spirv));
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
