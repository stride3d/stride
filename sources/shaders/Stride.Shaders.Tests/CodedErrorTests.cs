// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Errors that give a code and the file, line and column: an unknown type (SDSL0190), a missing parent shader (SDSL0191), an
/// assignment to a value (SDSL0103), a call that matches no method or intrinsic (SDSL0110, SDSL0109, SDSL0162), a resource in
/// a cbuffer (SDSL0316), a texture index of another size (SDSL0151), a method used as a value (SDSL0167), a local declared
/// twice (SDSL0101), and a stream read before any stage writes it (SDSL0194, found when the effect is mixed).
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
        // VL.Fuse's FuseCommonDraw: Sampler instead of SamplerState, in a parameter
        var message = CompileError("UnknownType", """
            shader UnknownType
            {
                float4 Fetch(Texture2D t, Sampler s, float2 uv) { return t.Sample(s, uv); }
            };
            """);
        Assert.Contains("UnknownType.sdsl(3,31): SDSL0190: Unknown type Sampler.", message);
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

    private void Write(string name, string code)
        => File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);

    private string CompileError(string name, string code)
    {
        Write(name, code);
        return Assert.Throws<InvalidOperationException>(() => new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL").LoadExternalBuffer(name, [], out _, out _, out _)).Message;
    }
}
