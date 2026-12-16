// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Errors that give a code and the file, line and column: an unknown type (SDSL0190), sampler or Sampler as a type (SDSL0319), a
/// missing parent shader (SDSL0191), an assignment to a value (SDSL0103), a call that matches no method or intrinsic (SDSL0110,
/// SDSL0109, SDSL0162), a resource in a cbuffer (SDSL0316), a texture index of another size (SDSL0151), a method used as a value
/// (SDSL0167), a local declared twice (SDSL0101), an append or consume buffer or a buffer counter (SDSL0180), and, found when the
/// effect is mixed, a stream read before any stage writes it (SDSL0194) and a call of the entry point of another stage (SDSL0328).
/// </summary>
public class CodedErrorTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-shader-coded-errors");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void UnknownTypeHasCodeAndLocation()
    {
        var message = CompileError("UnknownType", """
            shader UnknownType
            {
                float4 Fetch(Texture2D t, SamplerStates s, float2 uv) { return t.Sample(s, uv); }
            };
            """);
        Assert.Contains("UnknownType.sdsl(3,31): SDSL0190: Unknown type SamplerStates.", message);
    }

    // HLSL's sampler, and Sampler, which Stride 4.3 accepted (VL.VIOSOWarpBlend's members, VL.Fuse's FuseCommonDraw's parameter)
    [Theory]
    [InlineData("sampler Linear;", "Linear", "(4,5): SDSL0319: sampler is not a type in SDSL. Write SamplerState, or SamplerComparisonState for a comparison sampler.")]
    [InlineData("Sampler Linear;", "Linear", "(4,5): SDSL0319: Sampler is not a type in SDSL.")]
    [InlineData("stage sampler Linear;", "Linear", "(4,11): SDSL0319: sampler is not a type in SDSL.")]
    [InlineData("float4 Fetch(Texture2D t, Sampler s, float2 uv) { return t.Sample(s, uv); }", "Clamp", "(4,31): SDSL0319: Sampler is not a type in SDSL.")]
    [InlineData("float4 Fetch(float2 uv) { sampler s = Clamp; return Texture.Sample(s, uv); }", "Clamp", "(4,31): SDSL0319: sampler is not a type in SDSL.")]
    public void SamplerTypeHasCode(string declaration, string sampler, string expected)
    {
        var message = CompileError("SamplerType", $$"""
            shader SamplerType
            {
                Texture2D Texture;
                {{declaration}}
                SamplerState Clamp;
                float4 Read(float2 uv) { return Texture.Sample({{sampler}}, uv); }
            };
            """);
        Assert.True(message.Contains($"SamplerType.sdsl{expected}"), message);
    }

    [Fact]
    public void SamplerStateMemberCompiles()
    {
        Write("SamplerStateMember", """
            shader SamplerStateMember
            {
                stream float4 ColorTarget : SV_Target0;
                stream float2 TexCoord : TEXCOORD0;

                Texture2D Texture;
                SamplerState Linear;

                void PSMain()
                {
                    streams.ColorTarget = Texture.Sample(Linear, streams.TexCoord);
                }
            };
            """);
        new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL").LoadExternalBuffer("SamplerStateMember", [], out _, out _, out _);
    }

    [Fact]
    public void MissingParentShaderHasCodeAndLocation()
    {
        // VL.StandardLibs' BoxSDF inherits from a shader that isn't in the library
        Write("ShapeBase", "shader ShapeBase { float Size; };");
        var message = CompileError("MissingParent", """
            shader MissingParent : ShapeBase, HappyShape
            {
                float Twice() { return Size * 2; }
            };
            """);
        Assert.Contains("MissingParent.sdsl(1,35): SDSL0191: MissingParent inherits from HappyShape, but shader HappyShape can't be found.", message);
        Assert.Single(message.Split('\n'), line => line.Contains("SDSL"));
    }

    [Fact]
    public void AssignmentToAValueHasCodeAndLocation()
    {
        // StrideTerrainEditor's Terrain_Blend_Slope
        var message = CompileError("AssignToValue", """
            shader AssignToValue
            {
                float Blend()
                {
                    float amount = 0;
                    + amount = 1.0;
                    return amount;
                }
            };
            """);
        Assert.Contains("AssignToValue.sdsl(6,9): SDSL0103: + amount can't be assigned to: it is a value, not a variable.", message);
    }

    // DXC and FXC take a resource declared in a cbuffer out of it; SDSL asks for the rgroup that says so
    [Theory]
    [InlineData("stage Buffer<float4> Positions;", "SDSL0316: Positions is a Buffer<float4>, which a cbuffer can't hold: a cbuffer holds values. Declare it in 'rgroup PerDispatch' instead")]
    [InlineData("StructuredBuffer<float4> Positions;", "SDSL0316: Positions is a StructuredBuffer<float4>, which a cbuffer can't hold")]
    [InlineData("Texture2D<float4> Positions;", "SDSL0316: Positions is a Texture2D<float4>, which a cbuffer can't hold")]
    [InlineData("SamplerState Positions;", "SDSL0316: Positions is a SamplerState, which a cbuffer can't hold")]
    [InlineData("Texture2D<float4> Positions[2];", "SDSL0316: Positions is a Texture2D<float4>, which a cbuffer can't hold")]
    public void ResourceInCBufferHasCodeAndLocation(string member, string expected)
    {
        var message = CompileError("ResourceInCBuffer", $$"""
            shader ResourceInCBuffer
            {
                cbuffer PerDispatch
                {
                    {{member}}
                    float Scale;
                }
            };
            """);
        Assert.True(message.Contains("ResourceInCBuffer.sdsl(5,") && message.Contains(expected), message);
    }

    [Theory]
    [InlineData("return Missing(x);", "(6,16): SDSL0110: Use of undeclared identifier 'Missing'")]
    [InlineData("return lerp(x, 2);", "(6,16): SDSL0162: No overload of lerp(float, int) can take these arguments: lerp is an intrinsic: check the number and types of its arguments.")]
    [InlineData("return Values.Fetch(0).x;", "(6,23): SDSL0109: Could not resolve method Fetch in type Texture2D<float4>")]
    [InlineData("float y = 1; return y(x);", "(6,29): SDSL0162: No overload of y(float) can take these arguments: y is not a method.")]
    public void CallThatMatchesNothingHasCode(string body, string expected)
    {
        var message = CompileError("CallMatchesNothing", $$"""
            shader CallMatchesNothing
            {
                Texture2D Values;
                float Compute(float x)
                {
                    {{body}}
                }
            };
            """);
        Assert.Contains($"CallMatchesNothing.sdsl{expected}", message);
    }

    // As in DXC, a texture has no conversion for its index (VL.Fuse indexed a Texture2D with SV_DispatchThreadID.x)
    [Theory]
    [InlineData("Texture2D<float4>", "Values[id.x]", "(7,25): SDSL0151: Values[id.x]: the index is a uint, but a Texture2D<float4> takes a uint2, one value per coordinate, as in Values[uint2(id.x, 0)].")]
    [InlineData("Texture3D<float4>", "Values[id.xy]", "(7,25): SDSL0151: Values[id.xy]: the index is a uint2, but a Texture3D<float4> takes a uint3, one value per coordinate, as in Values[uint3(id.xy, 0)].")]
    [InlineData("Texture2D<float4>", "Values[id]", "(7,25): SDSL0151: Values[id]: the index is a uint3, but a Texture2D<float4> takes a uint2, one value per coordinate, as in Values[id.xy].")]
    [InlineData("RWTexture2D<float4>", "Values[id.x]", "(7,25): SDSL0151: Values[id.x]: the index is a uint, but a RWTexture2D<float4> takes a uint2")]
    [InlineData("RWTexture2D<float4>", "Out[0]; Values[id.x] = 1", "(7,33): SDSL0151: Values[id.x]: the index is a uint, but a RWTexture2D<float4> takes a uint2")]
    public void TextureIndexOfAnotherSizeHasCode(string texture, string read, string expected)
    {
        var message = CompileError("TextureIndexSize", $$"""
            shader TextureIndexSize
            {
                {{texture}} Values;
                RWBuffer<float4> Out;
                void Compute(uint3 id)
                {
                    Out[0] = {{read}};
                }
            };
            """);
        Assert.True(message.Contains($"TextureIndexSize.sdsl{expected}"), message);
    }

    // VL.Fuse generated float4(F, F, F, 1.0) for a method F; DXC: "too few elements in vector initialization"
    [Theory]
    [InlineData("return float4(Distance, Distance, Distance, 1.0);", "(6,23): SDSL0167: Distance is a method, but it is used here as a value. Call it with its arguments: Distance(...).")]
    [InlineData("float d = Distance; return d;", "(6,19): SDSL0167: Distance is a method")]
    public void MethodUsedAsAValueHasCode(string body, string expected)
    {
        var message = CompileError("MethodAsValue", $$"""
            shader MethodAsValue
            {
                float Distance(float3 position) { return length(position); }
                float4 Compute()
                {
                    {{body}}
                }
            };
            """);
        Assert.Contains($"MethodAsValue.sdsl{expected}", message);
    }

    // VL.Fuse generated two declarations of the same local; DXC: "redefinition of 'cell'"
    [Fact]
    public void LocalDeclaredTwiceHasCode()
    {
        var message = CompileError("DeclaredTwice", """
            shader DeclaredTwice
            {
                float Compute(float2 position)
                {
                    float2 cell = floor(position);
                    float2 cell = floor(position * 2);
                    return cell.x;
                }
            };
            """);
        Assert.Contains("DeclaredTwice.sdsl(6,16): SDSL0101: cell is already declared in this block.", message);
    }

    [Fact]
    public void LocalsOfSeparateBlocksCompile()
    {
        Write("SeparateBlocks", """
            shader SeparateBlocks
            {
                float Compute(float2 position)
                {
                    float sum = 0;
                    { float2 cell = floor(position); sum += cell.x; }
                    { float2 cell = floor(position * 2); sum += cell.x; }
                    return sum;
                }
            };
            """);
        new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL").LoadExternalBuffer("SeparateBlocks", [], out _, out _, out _);
    }

    // Append and consume buffers stay unsupported wherever they are declared
    [Theory]
    [InlineData("AppendStructuredBuffer<float4> Output;", "(3,5): SDSL0180: AppendStructuredBuffer<float4> is not supported: SDSL buffers have no hidden counter. Keep the elements in a RWStructuredBuffer<float4> and the count in a second buffer, a RWStructuredBuffer<uint> updated with InterlockedAdd.")]
    [InlineData("stage ConsumeStructuredBuffer<uint> Input;", "(3,11): SDSL0180: ConsumeStructuredBuffer<uint> is not supported: SDSL buffers have no hidden counter. Keep the elements in a RWStructuredBuffer<uint>")]
    [InlineData("AppendStructuredBuffer<float4> Outputs[2];", "(3,5): SDSL0180: AppendStructuredBuffer<float4> is not supported")]
    [InlineData("rgroup PerDispatch { AppendStructuredBuffer<float4> Output; }", "(3,26): SDSL0180: AppendStructuredBuffer<float4> is not supported")]
    [InlineData("rgroup PerDispatch { stage ConsumeStructuredBuffer<float4> Input; }", "(3,32): SDSL0180: ConsumeStructuredBuffer<float4> is not supported")]
    [InlineData("cbuffer PerDispatch { AppendStructuredBuffer<float4> Output; float Scale; }", "(3,27): SDSL0180: AppendStructuredBuffer<float4> is not supported")]
    [InlineData("struct Item { AppendStructuredBuffer<float4> Values; };", "(3,19): SDSL0180: AppendStructuredBuffer<float4> is not supported")]
    [InlineData("void Use() { AppendStructuredBuffer<float4> local; }", "(3,18): SDSL0180: AppendStructuredBuffer<float4> is not supported")]
    public void AppendOrConsumeBufferHasCode(string declaration, string expected)
    {
        var message = CompileError("AppendDeclared", $$"""
            shader AppendDeclared
            {
                {{declaration}}
            };
            """);
        Assert.True(message.Contains($"AppendDeclared.sdsl{expected}"), message);
    }

    [Theory]
    [InlineData("RWStructuredBuffer<float4> Output;", "IncrementCounter", "(6,23): SDSL0180: IncrementCounter() on a RWStructuredBuffer<float4> is not supported: SDSL buffers have no hidden counter. Keep the elements in a RWStructuredBuffer<float4> and the count in a second buffer, a RWStructuredBuffer<uint> updated with InterlockedAdd.")]
    [InlineData("RWStructuredBuffer<float4> Output;", "DecrementCounter", "(6,23): SDSL0180: DecrementCounter() on a RWStructuredBuffer<float4> is not supported")]
    [InlineData("rgroup PerDispatch { RWStructuredBuffer<float4> Output; }", "IncrementCounter", "(6,23): SDSL0180: IncrementCounter() on a RWStructuredBuffer<float4> is not supported")]
    public void BufferCounterHasCode(string declaration, string method, string expected)
    {
        var message = CompileError("CounterUsed", $$"""
            shader CounterUsed
            {
                {{declaration}}
                uint Next()
                {
                    return Output.{{method}}();
                }
            };
            """);
        Assert.True(message.Contains($"CounterUsed.sdsl{expected}"), message);
    }

    // A local declaration keeps the generic arguments of its type
    [Theory]
    [InlineData("StructuredBuffer<float4>", "float4", "values[0]")]
    [InlineData("Texture2D<uint4>", "uint4", "values.Load(int3(0, 0, 0))")]
    public void GenericLocalCompiles(string type, string result, string read)
    {
        Write("GenericLocal", $$"""
            shader GenericLocal
            {
                {{type}} Values;
                {{result}} Read()
                {
                    {{type}} values = Values;
                    return {{read}};
                }
            };
            """);
        new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL").LoadExternalBuffer("GenericLocal", [], out _, out _, out _);
    }

    // What SDSL0180 says to write instead
    [Fact]
    public void ExplicitBufferCounterCompiles()
    {
        Write("ExplicitCounter", """
            shader ExplicitCounter
            {
                rgroup PerDispatch
                {
                    RWStructuredBuffer<float4> Particles;
                    RWStructuredBuffer<uint> ParticleCount;
                }

                void Emit(float4 value)
                {
                    uint index;
                    InterlockedAdd(ParticleCount[0], 1, index);
                    Particles[index] = value;
                }

                float4 Take()
                {
                    uint previous;
                    InterlockedAdd(ParticleCount[0], -1, previous);
                    return Particles[previous - 1];
                }
            };
            """);
        new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL").LoadExternalBuffer("ExplicitCounter", [], out _, out _, out _);
    }

    [Fact]
    public void StreamReadButNeverWrittenHasCodeAndLocation()
    {
        Write("StreamNeverWritten", """
            shader StreamNeverWritten
            {
                stream float4 Position : POSITION;
                stream float4 ShadingPosition : SV_Position;
                stream float4 ColorTarget : SV_Target0;
                stream float3 Normal;

                void VSMain()
                {
                    streams.ShadingPosition = streams.Position;
                }

                void PSMain()
                {
                    streams.ColorTarget = float4(streams.Normal, 1);
                }
            };
            """);
        var mixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"));
        var log = new LoggerResult();
        var exception = Assert.Throws<InvalidOperationException>(() => mixer.MergeSDSL(new ShaderClassSource("StreamNeverWritten"), new ShaderMixer.Options(true), log, out _, out _, out _, out _));
        Assert.Contains("StreamNeverWritten.sdsl(15,9): SDSL0194: Stream Normal is read by PSMain before any stage writes it, and it has no semantic", exception.Message);
    }

    // The wrapper of the second stage would call the copy of the first: the module fails validation, or draws black.
    // The order of the stages doesn't matter, nor whether a helper makes the call.
    [Theory]
    [InlineData("", "VSMain();", "(13,9): SDSL0328: PSMain runs in the pixel shader and calls VSMain, the entry point of the vertex shader.")]
    [InlineData("Helper();", "", "(4,5): SDSL0328: Helper runs in the vertex shader and calls PSMain, the entry point of the pixel shader.")]
    public void CallOfAnotherStageEntryPointHasCodeAndLocation(string vertexCall, string pixelCall, string expected)
    {
        Write("EntryPointCalledByOtherStage", $$"""
            shader EntryPointCalledByOtherStage
            {
                stream float4 Position : POSITION; stream float4 ShadingPosition : SV_Position; stream float4 ColorTarget : SV_Target0;
                void Helper() { PSMain(); }
                void VSMain()
                {
                    streams.ShadingPosition = float4(streams.Position.xy, 0, 1);
                    {{vertexCall}}
                }
                void PSMain()
                {
                    streams.ColorTarget = float4(0.2, 0.4, 0.6, 1);
                    {{pixelCall}}
                }
            };
            """);
        var mixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"));
        var exception = Assert.Throws<InvalidOperationException>(() => mixer.MergeSDSL(new ShaderClassSource("EntryPointCalledByOtherStage"), new ShaderMixer.Options(true), new LoggerResult(), out _, out _, out _, out _));
        Assert.Contains($"EntryPointCalledByOtherStage.sdsl{expected}", exception.Message);
    }

    private void Write(string name, string code)
        => File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);

    private string CompileError(string name, string code)
    {
        Write(name, code);
        return Assert.Throws<InvalidOperationException>(() => new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL").LoadExternalBuffer(name, [], out _, out _, out _)).Message;
    }
}
