// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders.Parsing;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsers.Tests;

public class ParlotParsingTests
{
    public const string BlogPostShader = """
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

    [Fact]
    public void BlogPostShaderParses()
    {
        var result = SDSLParser.Parse(BlogPostShader);
        Assert.Empty(result.Errors);
        var file = Assert.IsType<ShaderFile>(result.AST);
        var ns = Assert.Single(file.Namespaces);
        Assert.Equal("MyNameSpace", ns.Namespace?.Name);
        var shader = Assert.IsType<ShaderClass>(Assert.Single(ns.Declarations));
        Assert.Equal("Parent", shader.Name.Name);
        Assert.Equal(4, shader.Elements.Count);
    }

    [Theory]
    [InlineData("0u8", "8-bit and 16-bit")]
    [InlineData("0u16", "8-bit and 16-bit")]
    [InlineData("0xFFi16", "8-bit and 16-bit")]
    [InlineData("1i8", "8-bit and 16-bit")]
    [InlineData("1ux", "Invalid suffix 'ux'")]
    [InlineData("1uu", "Invalid suffix 'uu'")]
    [InlineData("1lL", "Invalid suffix 'lL'")]
    [InlineData("0x10q", "Invalid suffix 'q'")]
    [InlineData("18446744073709551616", "too large")]
    [InlineData("0x10000000000000000", "bigger than ulong")]
    [InlineData("09", null)]
    [InlineData("0x", null)]
    public void InvalidIntegerLiteralInShaderReportsExactError(string literal, string? expected)
    {
        var error = SDSLParser.Parse($"shader S {{ void F() {{ int x = {literal}; }} }};").Errors[0];
        if (expected is not null)
            Assert.Contains(expected, error.Message);
    }
}
