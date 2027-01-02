// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders.Parsing;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Code that FXC and Stride 4.3 also reject, but where the parse error now says why:
/// a reserved word as a name (SDSL0048), code after the end of a shader (SDSL0049)
/// and code that ends before a closing brace (SDSL0051).
/// </summary>
public class ParseErrorMessageTests
{
    [Theory]
    [InlineData("shader S { SamplerState Linear;", "shader S")]
    [InlineData("shader S { float4 F() { return 0; }", "shader S")]
    [InlineData("shader S { cbuffer PerDraw { float a; }", "shader S")]
    [InlineData("shader S { cbuffer PerDraw { float a;", "cbuffer PerDraw")]
    [InlineData("shader S { rgroup PerDraw { Texture2D T;", "rgroup PerDraw")]
    [InlineData("namespace N.M { shader S { };", "namespace N.M")]
    [InlineData("shader S\n{\n    float4 F()\n    {\n        return 0;", "the block that starts on line 4")]
    [InlineData("shader S { void F() { switch (1) { case 0: break;", "the switch that starts on line 1")]
    public void CodeThatEndsBeforeAClosingBraceSaysSo(string code, string opened)
    {
        var error = SDSLParser.Parse(code).Errors[0];
        Assert.Equal($"SDSL0051: The code ends inside {opened}, before its closing brace. Add the missing '}}'", error.Message);
        Assert.Equal(code.Length, error.Location.Position);
    }

    [Theory]
    [InlineData("shader S { cbuffer PerDraw { float a; } }")]
    [InlineData("shader S { rgroup PerDraw { Texture2D T; } }")]
    [InlineData("namespace N { shader S { void F() { switch (1) { case 0: break; } } } }")]
    public void ClosingBracesAtTheEndOfTheCodeAreFine(string code)
    {
        var result = SDSLParser.Parse(code);
        Assert.True(result.Errors.Count == 0, string.Join("\n", result.Errors.Select(x => x.ToString())));
    }

    [Theory]
    // VL.Fuse's FuseMeshLibrarySampling: `triangle` is a geometry shader primitive type
    [InlineData("shader S { void F() { int triangle=1<2?3:4; } };", "triangle")]
    [InlineData("shader S { void F() { float4 texture = 0; } };", "texture")]
    [InlineData("shader S { void F() { int a, line[2]; } };", "line")]
    [InlineData("shader S { float point; };", "point")]
    public void ReservedWordAsANameSaysSo(string code, string word)
    {
        // The enclosing parsers add their general errors after it, as for any parse error
        var errors = SDSLParser.Parse(code).Errors;
        Assert.StartsWith($"SDSL0048: '{word}' is a reserved word and can't be a name.", errors[0].Message);
        Assert.DoesNotContain(errors, x => x.Message.StartsWith("SDSL0049"));
    }

    [Fact]
    public void NamesThatStartWithAReservedWordAreFine()
    {
        var result = SDSLParser.Parse("shader S { void F() { int triangleCount = 1; float pointSize; } float lineWidth; };");
        Assert.True(result.Errors.Count == 0, string.Join("\n", result.Errors.Select(x => x.ToString())));
    }

    // Only a declaration shape gets SDSL0048: a method named `point` keeps the general error
    [Fact]
    public void AReservedMethodNameKeepsTheGeneralError()
    {
        var errors = SDSLParser.Parse("shader S { float4 point(float4 a) { return a; } };").Errors;
        Assert.StartsWith("SDSL0001", errors[0].Message);
    }

    [Theory]
    // VL.Addons' AutoColor_Pass2: DX9 effect globals after the shader
    [InlineData("shader S { };\nfloat PW <float uimin=1.0;> = 15.0;")]
    [InlineData("namespace N;\nshader S { };\nfloat PW;")]
    [InlineData("namespace N { shader S { }; float PW; }")]
    public void CodeAfterTheShaderSaysSo(string code)
    {
        var error = SDSLParser.Parse(code).Errors[0];
        Assert.StartsWith("SDSL0049: Code after the end of shader S.", error.Message);
        Assert.EndsWith(": float", error.ToString());
    }

    [Theory]
    [InlineData("return a + ;", ";")]
    [InlineData("return a +\n}", "}")]
    [InlineData("return a * (b - );", ")")]
    [InlineData("float4 c = a + ;", ";")]
    [InlineData("c = a + ;", ";")]
    [InlineData("if (a && ) { }", ")")]
    [InlineData("F(a + );", ")")]
    [InlineData("return a b;", "b")]
    [InlineData("int b = 1 }", "}")]
    public void ErrorIsAtTheBadToken(string statement, string token)
    {
        var code = $"shader S\n{{\n    float4 F()\n    {{\n        {statement}\n    }}\n}};";
        var error = SDSLParser.Parse(code).Errors[0];
        Assert.EndsWith($": {token}", error.ToString());
        Assert.Equal(code[..error.Location.Position].Count(c => c == '\n') + 1, error.Location.Line);
    }

    [Theory]
    [InlineData("shader S { void F() { return a +", "")]
    [InlineData("shader S { void F() { return a", "")]
    [InlineData("shader S { float a", "")]
    public void ErrorAtTheEndOfTheCodeCanBeWritten(string code, string token)
    {
        var error = SDSLParser.Parse(code).Errors[0];
        Assert.EndsWith($": {token}", error.ToString());
    }

    // These errors name the token themselves
    [Theory]
    [InlineData("shader S { void F() { int triangle=1<2?3:4; } };", "triangle")]
    [InlineData("shader S { float point; };", "point")]
    public void ReservedWordErrorIsAtTheWord(string code, string word)
    {
        Assert.EndsWith($": {word}", SDSLParser.Parse(code).Errors[0].ToString());
    }

    [Fact]
    public void CodeAfterParamsKeepsTheGeneralError()
    {
        var errors = SDSLParser.Parse("params P { bool A; }\nfloat PW;").Errors;
        Assert.StartsWith("SDSL0001", errors[0].Message);
    }

    [Theory]
    [InlineData("shader S { void F() { int b = 1 } };", "SDSL0033", "}")]
    [InlineData("shader S { void F() { G(a; } };", "SDSL0018", ";")]
    [InlineData("shader S { void F() { for (int i = 0; i < 3; i++ { } } };", "SDSL0018", "{")]
    [InlineData("shader S { void F() { float a[3] = { 1, 2 3 }; } };", "SDSL0001", "3")]
    [InlineData("shader S { float2 F() { return float2(1, 2, 3); } };", "SDSL0005", "3")]
    [InlineData("shader S { void F() { float2 v = float2(1, 2, 3); } };", "SDSL0005", "3")]
    [InlineData("shader S { float4 Shade(float4 a); };", "SDSL0040", ";")]
    public void CommonMistakesKeepSpecificParseErrors(string code, string errorCode, string token)
    {
        var error = SDSLParser.Parse(code).Errors[0];
        Assert.StartsWith(errorCode, error.Message);
        Assert.EndsWith($": {token}", error.ToString());
    }
}
