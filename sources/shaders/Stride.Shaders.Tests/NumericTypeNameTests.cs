// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// HLSL's other names of the numeric types are their short type, as in DXC: <c>vector&lt;float, 3&gt;</c> is <c>float3</c>,
/// <c>matrix&lt;float, 3, 4&gt;</c> is <c>float3x4</c>, and a minimum-precision type is its 32-bit type (<c>min16float4</c> is <c>float4</c>).
/// </summary>
public class NumericTypeNameTests
{
    [Theory]
    [InlineData("vector<float, 3>", "float3", ".x")]
    [InlineData("vector < uint , 2 >", "uint2", ".x")]
    [InlineData("vector<min16float, 4>", "float4", ".x")]
    [InlineData("matrix<float, 3, 3>", "float3x3", "[0][0]")]
    [InlineData("matrix<float, 2, 4>", "float2x4", "[0][0]")]
    [InlineData("matrix<float, 4, 2>", "float4x2", "[0][0]")]
    [InlineData("matrix", "float4x4", "[0][0]")]
    [InlineData("min16float4", "float4", ".x")]
    [InlineData("min10float", "float", "")]
    [InlineData("min16int2", "int2", ".x")]
    [InlineData("min12int", "int", "")]
    [InlineData("min16uint3", "uint3", ".x")]
    [InlineData("min16float3x3", "float3x3", "[0][0]")]
    public void MemberHasTheShortType(string type, string shortType, string read)
    {
        var member = Compile(Shader(type, read)).Single(x => x.RawName == "Member");
        var expected = Compile(Shader(shortType, read)).Single(x => x.RawName == "Member");

        Assert.Equal(expected.Type, member.Type);
        Assert.Equal((expected.Offset, expected.Size), (member.Offset, member.Size));

        static string Shader(string type, string read) => $$"""
            shader NumericTypeName
            {
                stream float4 ColorTarget : SV_Target0;
                {{type}} Member;
                void PSMain() { streams.ColorTarget = (float)Member{{read}}; }
            };
            """;
    }

    private static EffectValueDescription[] Compile(string code)
    {
        var log = new LoggerResult();
        Assert.True(new ShaderMixer(new ShaderLoader()).MergeSDSL(new ShaderClassString("NumericTypeName", code), new ShaderMixer.Options(true), log, out _, out var reflection, out _, out _), log.ToText());
        Assert.False(log.HasErrors, log.ToText());
        return [.. reflection!.ConstantBuffers.SelectMany(x => x.Members)];
    }
}
