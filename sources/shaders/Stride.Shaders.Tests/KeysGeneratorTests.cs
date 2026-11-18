// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Stride.Shaders.Parsing.SDFX;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// The keys generator (<see cref="EffectGenerator"/>) on a shader, then the C# compiler on what it generates: the keys build.
/// </summary>
public class KeysGeneratorTests
{
    // A key of a struct type needs a C# struct of the same name (written by hand, like DirectionalLightData); static and
    // groupshared members are not parameters
    [Fact]
    public void GeneratedKeysBuild()
    {
        var shader = """
            namespace Stride.Shaders.Tests.Keys;

            shader KeysGeneratorCheck
            {
                struct KeysWithCSharpType
                {
                    float4 A;
                };

                struct KeysWithoutCSharpType
                {
                    float4 B;
                };

                static KeysWithoutCSharpType StaticStruct;
                groupshared float4 Shared[4];
                KeysWithoutCSharpType GlobalStruct;

                cbuffer PerDraw
                {
                    KeysWithCSharpType WithType;
                    KeysWithoutCSharpType WithoutType;
                    float4 Plain;
                };
            };
            """;
        var csharp = """
            namespace Stride.Shaders.Tests.Keys
            {
                public struct KeysWithCSharpType
                {
                    public System.Numerics.Vector4 A;
                }
            }
            """;

        var (generated, errors, _) = Build(shader, csharp);

        Assert.Empty(errors);
        Assert.Contains("ValueParameterKey<KeysWithCSharpType> WithType", generated);
        Assert.Contains("ValueParameterKey<Vector4> Plain", generated);
        Assert.Contains("// No key for WithoutType: no C# type KeysWithoutCSharpType for its struct type", generated);
        Assert.Contains("// No key for GlobalStruct: no C# type KeysWithoutCSharpType for its struct type", generated);
        Assert.DoesNotContain("StaticStruct", generated);
        Assert.DoesNotContain("Shared", generated);
    }

    // An initializer list as a default value: the C# constructor takes the same values in the same order
    [Fact]
    public void InitializerListDefaultsBuild()
    {
        var shader = """
            namespace Stride.Shaders.Tests.Keys;

            shader KeysGeneratorCheck
            {
                cbuffer PerDraw
                {
                    float3 Direction = { 0, -1.5, 1 };
                    int2 Cell = { 1, -2 };
                    float4x4 Transform = { {1, 0, 0, 0}, {0, 1, 0, 0}, {0, 0, 1, 0}, {0, 0, 0, 1} };
                    float2 NotLiteral = { Cell.x, 0 };
                };
            };
            """;

        var (generated, errors, _) = Build(shader, "");

        Assert.Empty(errors);
        Assert.Contains("ParameterKeys.NewValue<Vector3>(new Vector3(0f, -1.5f, 1f))", generated);
        Assert.Contains("ParameterKeys.NewValue<Int2>(new Int2(1, -2))", generated);
        Assert.Contains("ParameterKeys.NewValue<Matrix4x4>(new Matrix4x4(1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f))", generated);
        // A default the key can't hold: none
        Assert.Contains("ParameterKeys.NewValue<Vector2>()", generated);
    }

    // A bool of a cbuffer takes 4 bytes, so the key of a bool vector is an IntN of 1 and 0
    [Fact]
    public void BoolVectorKeysAreIntVectors()
    {
        var shader = """
            namespace Stride.Shaders.Tests.Keys;

            shader KeysGeneratorCheck
            {
                cbuffer PerDraw
                {
                    bool2 Mask = bool2(true, false);
                    bool3 Flags = { false, true, true };
                    bool4 Plain;
                };
            };
            """;

        var (generated, errors, _) = Build(shader, "");

        Assert.Empty(errors);
        Assert.Contains("ParameterKeys.NewValue<Int2>(new Int2(1, 0))", generated);
        Assert.Contains("ParameterKeys.NewValue<Int3>(new Int3(0, 1, 1))", generated);
        Assert.Contains("ValueParameterKey<Int4> Plain", generated);
    }

    // The key of a uint vector is an IntN of the same bits, as Effect creates it from the reflection
    [Fact]
    public void UIntVectorKeysAreIntVectors()
    {
        var shader = """
            namespace Stride.Shaders.Tests.Keys;

            shader KeysGeneratorCheck
            {
                cbuffer PerDraw
                {
                    uint2 Cell = uint2(1, 2);
                    uint3 Size = { 3, 4, 4294967295 };
                    uint4 Plain;
                    uint Count = 5;
                };
            };
            """;

        var (generated, errors, _) = Build(shader, "");

        Assert.Empty(errors);
        Assert.Contains("ParameterKeys.NewValue<Int2>(new Int2(1, 2))", generated);
        Assert.Contains("ParameterKeys.NewValue<Int3>(new Int3(3, 4, -1))", generated);
        Assert.Contains("ValueParameterKey<Int4> Plain", generated);
        Assert.Contains("ParameterKeys.NewValue<uint>(5u)", generated);
    }

    // A SamplerComparisonState is a SamplerState for C#, and a shader with only samplers gets their keys
    [Fact]
    public void SamplerComparisonStateKeyIsSamplerState()
    {
        var shader = """
            namespace Stride.Shaders.Tests.Keys;

            shader KeysGeneratorCheck
            {
                SamplerComparisonState Shadow;
                stage SamplerComparisonState ShadowLess
                {
                    Filter = COMPARISON_MIN_MAG_LINEAR_MIP_POINT;
                    ComparisonFunc = Less;
                };
                SamplerState Linear;
            };
            """;

        var (generated, errors, _) = Build(shader, "");

        Assert.Empty(errors);
        Assert.Contains("ObjectParameterKey<SamplerState> Shadow ", generated);
        Assert.Contains("ObjectParameterKey<SamplerState> ShadowLess ", generated);
        Assert.Contains("ObjectParameterKey<SamplerState> Linear ", generated);
    }

    // vector<T, N>, matrix<T, R, C> and the minimum-precision types are their short type (min16float4 is float4), as in DXC
    [Theory]
    [InlineData("vector<float, 3>", "Vector3")]
    [InlineData("vector<int, 2>", "Int2")]
    [InlineData("vector < uint , 4 >", "Int4")]
    [InlineData("vector<float, 1>", "float")]
    [InlineData("matrix<float, 4, 4>", "Matrix4x4")]
    [InlineData("matrix", "Matrix4x4")]
    [InlineData("min16float", "float")]
    [InlineData("min16float4", "Vector4")]
    [InlineData("min10float2", "Vector2")]
    [InlineData("min16int3", "Int3")]
    [InlineData("min12int", "int")]
    [InlineData("min16uint2", "Int2")]
    [InlineData("min16float4x4", "Matrix4x4")]
    [InlineData("vector<min16float, 3>", "Vector3")]
    public void HlslTypeNamesHaveTheKeyOfTheirType(string type, string keyType)
    {
        var (generated, errors, warnings) = Build($"shader KeysGeneratorCheck {{ {type} Member; }};", "");

        Assert.Empty(errors);
        Assert.Empty(warnings);
        Assert.Contains($"ValueParameterKey<{keyType}> Member ", generated);
    }

    // A key of a typedef type has the key of its type
    [Fact]
    public void TypeDefKeysHaveTheirType()
    {
        var shader = """
            namespace Stride.Shaders.Tests.Keys;

            shader KeysGeneratorCheck
            {
                typedef float4 Tint;
                typedef float Weights[4];
                typedef Texture2D<float4> ColorMap;

                ColorMap Map;

                cbuffer PerDraw
                {
                    [Color] Tint Color;
                    Weights Factors;
                    float Plain[4];
                };
            };
            """;

        var (generated, errors, _) = Build(shader, "");

        Assert.Empty(errors);
        Assert.Contains("ValueParameterKey<Color4> Color", generated);
        Assert.Contains("ObjectParameterKey<Texture> Map", generated);
        var factors = generated.Split('\n').Single(x => x.Contains(" Factors ")).Trim();
        var plain = generated.Split('\n').Single(x => x.Contains(" Plain ")).Trim();
        Assert.Equal(plain.Replace("Plain", "Factors"), factors);
    }

    // A key needs a C# type of the same size as the member: a Matrix4x4 key would write past a float3x3. Such a member gets no key,
    // and a warning on its name.
    [Theory]
    [InlineData("float2x2", "float2x2")]
    [InlineData("float3x3", "float3x3")]
    [InlineData("float3x4", "float3x4")]
    [InlineData("float4x3", "float4x3")]
    [InlineData("row_major float3x3", "float3x3")]
    [InlineData("float3x3", "float3x3", "[2]")]
    [InlineData("half3x3", "half3x3")]
    [InlineData("double4x4", "double4x4")]
    [InlineData("int3x3", "int3x3")]
    [InlineData("uint2x2", "uint2x2")]
    [InlineData("bool2x2", "bool2x2")]
    [InlineData("long2", "long2")]
    [InlineData("ulong3", "ulong3")]
    [InlineData("matrix<float, 3, 3>", "float3x3")]
    [InlineData("matrix<int, 4, 4>", "int4x4")]
    [InlineData("min16float3x3", "float3x3")]
    public void MemberWithoutCSharpTypeGetsNoKey(string type, string typeName, string array = "")
    {
        var shader = $$"""
            namespace Stride.Shaders.Tests.Keys;

            shader KeysGeneratorCheck
            {
                {{type}} Member{{array}};
                float4x4 Transform;
            };
            """;

        var (generated, errors, warnings) = Build(shader, "");

        Assert.Empty(errors);
        Assert.Contains($"// No key for Member: no C# type for {typeName}", generated);
        Assert.DoesNotContain("> Member", generated);
        Assert.Contains("ValueParameterKey<Matrix4x4> Transform", generated);
        Assert.Contains($"KeysGeneratorCheck.sdsl(5,{type.Length + 6}): warning SDSL0326: Member gets no parameter key, as its type {typeName} has no C# type", Assert.Single(warnings));
    }

    // half members are keyed as float, as the half vectors are
    [Fact]
    public void HalfMatrixKeyIsMatrix()
    {
        var (generated, errors, warnings) = Build("shader KeysGeneratorCheck { half4x4 Transform; };", "");

        Assert.Empty(errors);
        Assert.Empty(warnings);
        Assert.Contains("ValueParameterKey<Matrix4x4> Transform", generated);
    }

    [Fact]
    public void PreprocessorErrorNamesTheFileAndLine()
    {
        var (generated, errors, _) = Build("shader KeysGeneratorCheck { };\n#error bad thing\n", "");

        Assert.Equal("// The errors of this file are in the build output\n", generated);
        Assert.Contains("KeysGeneratorCheck.sdsl(2,2): #error bad thing", Assert.Single(errors));
    }

    // The compiler doesn't show an #error of generated code when the project's own code has errors: the error is a diagnostic of the file
    [Theory]
    [InlineData("Shader.sdsl", "shader S\n{\n    float F() { return 1 }\n};", "Shader.sdsl(3,")]
    [InlineData("Effects.sdfx", "namespace Game\n{\n    effect E\n    {\n        using params P;\n        using params P;\n    }\n}", "Effects.sdfx(6,9): error SDSL: Unexpected declaration of using params. This variable is already declared in this scope")]
    [InlineData("Effects.sdfx", "namespace Game\n{\n    shader S { float4 F() { return 0; } };\n}", "Effects.sdfx(3,5): error SDSL: 'Effects.sdfx' contains a 'shader' declaration.")]
    [InlineData("Effects.sdfx", "namespace Game\n{\n    shader E\n    {\n        mixin A;\n        mixin child B;\n    };\n}", "Effects.sdfx(3,5): error SDSL0313: An .sdfx file declares an effect with 'effect', not 'shader': write 'effect E'")]
    [InlineData("Effects.sdfx", "partial shader E { mixin A; }", "Effects.sdfx(1,9): error SDSL0313: An .sdfx file declares an effect with 'effect', not 'shader': write 'partial effect E'")]
    public void AnErrorOfAShaderFileIsADiagnosticOfThatFile(string path, string text, string message)
    {
        var (generated, errors, _) = Build([(path, text)], "using Game.Missing; class UsesTheEffects { }");

        Assert.Equal("// The errors of this file are in the build output\n", generated);
        Assert.Contains(errors, x => x.Contains(message));
        Assert.Contains(errors, x => x.Contains("error CS0246"));
    }

    private static (string Generated, List<string> Errors, List<string> Warnings) Build(string shader, string csharp) => Build([("KeysGeneratorCheck.sdsl", shader)], csharp);

    // Runs the generator on the shader files and compiles its output with the C# source
    private static (string Generated, List<string> Errors, List<string> Warnings) Build((string Path, string Text)[] files, string csharp)
    {
        // The assemblies the generated keys use
        var references = new[] { typeof(object), typeof(Stride.Rendering.ParameterKeys), typeof(System.Numerics.Vector4), typeof(Stride.Core.Mathematics.Color4), typeof(Stride.Graphics.Texture), typeof(Stride.Core.DataContractAttribute), typeof(Stride.Shaders.ShaderMixinSource) }
            .Select(x => x.Assembly.Location)
            .Concat(Directory.EnumerateFiles(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "*.dll").Where(x => Path.GetFileName(x) is "System.Runtime.dll" or "netstandard.dll" or "System.Collections.dll"))
            .Distinct()
            .Select(x => MetadataReference.CreateFromFile(x))
            .ToList();
        var compilation = CSharpCompilation.Create("KeysGeneratorCheck", [CSharpSyntaxTree.ParseText(csharp)], references, new(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new EffectGenerator().AsSourceGenerator()], additionalTexts: [.. files.Select(x => new ShaderText(x.Path, x.Text))]);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        var generated = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(x => x.ToString()));
        var diagnostics = generatorDiagnostics.Concat(output.GetDiagnostics()).ToList();
        return (generated, Messages(DiagnosticSeverity.Error), Messages(DiagnosticSeverity.Warning));

        List<string> Messages(DiagnosticSeverity severity) => diagnostics.Where(x => x.Severity == severity).Select(x => x.ToString()).ToList();
    }

    private sealed class ShaderText(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text, Encoding.UTF8);
    }
}
