// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A typedef is a member of a shader: its names stand for its type in that shader only. The forms of HLSL it doesn't support are
/// SDSL0324, and a name that is already a type is SDSL0325. The render test <c>TypeDefs</c> checks the values.
/// </summary>
public class TypeDefTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-shader-typedefs");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private const string Base = """
        namespace Stride.Shaders.Tests;

        shader TypeDefBase
        {
            typedef int BaseOnly;

            struct BaseData
            {
                float A;
            };
        };
        """;

    private const string Helper = """
        namespace Stride.Shaders.Tests;

        shader TypeDefHelper
        {
            float Compute() { return 1; }
        };
        """;

    [Theory]
    // Scalar, vector and matrix, in members, parameters, return types, locals and casts
    [InlineData("typedef float Real; typedef float3 Direction; typedef float3x3 Basis; Real Scale; Direction Up; Basis Rotation; Real Length(Direction d) { return length(d); } float Value() { Basis b = Rotation; Real r = (Real)Length(mul(Up, b)); return r * Scale; }")]
    // Several names, and a typedef of a typedef
    [InlineData("typedef float Real, Amount; typedef Amount Weight; Real A; Weight B; float Value() { return A + B; }")]
    // A struct of this shader, and a field of a typedef type in a struct declared after it
    [InlineData("typedef int Mode; struct Settings { Mode Kind; float Scale; }; typedef Settings Config; Config Current; float Value() { return Current.Kind * Current.Scale; }")]
    // A struct of an inherited shader
    [InlineData("typedef BaseData Data; Data Current; float Value() { return Current.A; }")]
    // Arrays: of the typedef, and in the typedef
    [InlineData("typedef float Real; typedef float Weights[4]; Real Values[3]; Weights W; float Value() { Weights local[2]; local[1] = W; return Values[2] + local[1][3]; }")]
    // A resource type
    [InlineData("typedef Texture2D<float4> ColorMap; ColorMap Map; SamplerState Linear; float Value() { return Map.SampleLevel(Linear, float2(0, 0), 0).x; }")]
    // A static method
    [InlineData("typedef float Real; static Real Twice(Real x) { return x * 2; } float Value() { return Twice(1); }")]
    public void TypeDefCompiles(string members)
    {
        var (ok, log) = Mix(members);
        Assert.True(ok, log);
    }

    // A shader that inherits the typedef doesn't see its name, and can declare the same name
    [Fact]
    public void NameWorksOnlyInTheShaderThatDeclaresIt()
    {
        var (ok, log) = Mix("float Value() { BaseOnly mode = 1; return mode; }");
        Assert.False(ok);
        Assert.Contains("TypeDef.sdsl(9,21): SDSL0190: Unknown type BaseOnly.", log);

        (ok, log) = Mix("typedef float BaseOnly; BaseOnly Mode; float Value() { return Mode; }");
        Assert.True(ok, log);
    }

    [Theory]
    [InlineData("typedef float Real;\n", "(1,1): SDSL0324: A typedef outside a shader is not supported. Declare it in the shader that uses it: its name works only in that shader.")]
    [InlineData("namespace Stride.Shaders.Tests\n{\n    typedef float Real;\n}\n", "(3,5): SDSL0324: A typedef outside a shader is not supported.")]
    public void TypeDefOutsideAShader(string code, string expected)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "TypeDefOutside.sdsl"), code + "shader TypeDefOutside { };\n");
        var message = Assert.Throws<InvalidOperationException>(() => Loader().LoadExternalBuffer("TypeDefOutside", [], out _, out _, out _)).Message;
        Assert.Contains($"TypeDefOutside.sdsl{expected}", message);
    }

    [Theory]
    [InlineData("float Value() { typedef float Real; return 1; }", "(9,21): SDSL0324: A typedef in a method is not supported. Declare it in the shader, outside the methods.")]
    [InlineData("typedef const float Real; float Value() { return 1; }", "(9,13): SDSL0324: const in a typedef is not supported. Write const where the type is used.")]
    [InlineData("typedef row_major float4x4 Transform; float Value() { return 1; }", "(9,13): SDSL0324: row_major in a typedef is not supported. Write row_major where the type is used.")]
    [InlineData("typedef column_major float4x4 Transform; float Value() { return 1; }", "(9,13): SDSL0324: column_major in a typedef is not supported.")]
    [InlineData("typedef struct { float A; } Data; float Value() { return 1; }", "(9,13): SDSL0324: struct in a typedef is not supported. Declare the struct on its own (struct Name { ... };), then use its name, or write typedef Name OtherName;.")]
    [InlineData("struct Data { float A; }; typedef struct Data Other; float Value() { return 1; }", "(9,39): SDSL0324: struct in a typedef is not supported.")]
    [InlineData("typedef TypeDefHelper Helper; float Value() { return 1; }", "(9,13): SDSL0324: A typedef of shader TypeDefHelper is not supported. A typedef names a value, struct, array or resource type: write the shader name where it is used.")]
    [InlineData("typedef TypeDefHelper Helpers[2]; float Value() { return 1; }", "(9,13): SDSL0324: A typedef of shader TypeDefHelper is not supported.")]
    [InlineData("typedef float LinkType; float Value() { return 1; }", "(9,19): SDSL0325: typedef LinkType: LinkType is already the name of a type. Give the typedef another name.")]
    [InlineData("typedef float Real; typedef int Real; float Value() { return 1; }", "(9,37): SDSL0325: typedef Real: Real is already the name of a type.")]
    [InlineData("struct Data { float A; }; typedef float Data; float Value() { return 1; }", "(9,45): SDSL0325: typedef Data: Data is already the name of a type.")]
    [InlineData("typedef float Data; struct Data { float A; }; float Value() { return 1; }", "(9,19): SDSL0325: typedef Data: Data is already the name of a type.")]
    [InlineData("typedef float BaseData; float Value() { return 1; }", "(9,19): SDSL0325: typedef BaseData: BaseData is already the name of a type.")]
    [InlineData("typedef float TypeDefHelper; float Value() { return 1; }", "(9,19): SDSL0325: typedef TypeDefHelper: TypeDefHelper is already the name of a type.")]
    [InlineData("typedef int float; float Value() { return 1; }", "(9,17): SDSL0048: 'float' is a reserved word and can't be a name.")]
    public void UnsupportedTypeDefIsAnError(string members, string expected)
    {
        var (ok, log) = Mix(members);
        Assert.False(ok);
        Assert.Contains($"TypeDef.sdsl{expected}", log);
    }

    private ShaderLoader Loader() => new(sourceDir.FullName, "./assets/Stride/SDSL");

    private (bool ok, string log) Mix(string members)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "TypeDefBase.sdsl"), Base);
        File.WriteAllText(Path.Combine(sourceDir.FullName, "TypeDefHelper.sdsl"), Helper);
        File.WriteAllText(Path.Combine(sourceDir.FullName, "TypeDef.sdsl"), $$"""
            namespace Stride.Shaders.Tests;

            shader TypeDef : TypeDefBase
            {
                stream float4 ColorTarget : SV_Target0;

                void PSMain() { streams.ColorTarget = float4(Value(), 0, 0, 1); }

                {{members}}
            };
            """);

        var log = new LoggerResult();
        bool ok;
        try
        {
            ok = new ShaderMixer(Loader()).MergeSDSL(new ShaderClassSource("TypeDef"), new ShaderMixer.Options(true), log, out _, out _, out _, out _);
        }
        catch (InvalidOperationException e)
        {
            // A shader that doesn't compile stops the mixer with its errors
            return (false, e.Message);
        }

        return (ok, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
    }
}
