// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A generic value given as text (by an effect or a <see cref="ShaderClassSource"/>) sets a bool, a number, a vector or the name
/// of a LinkType, Semantic or MemberName parameter. A parameter of another type is SDSL0119.
/// </summary>
public class GenericValueTypeTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-shader-generic-value");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("float4x4", "MatrixValues.Matrix")]
    [InlineData("float4x4", "float4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1)")]
    [InlineData("float", "MatrixValues.Scale")]
    public void AValueOfAnotherTypeIsReported(string type, string value)
    {
        var (ok, log) = Mix("KeyValue", type, value);
        Assert.False(ok);
        Assert.Contains($"SDSL0119: Generic parameter 'Name' of KeyValue has type {type}, which can't take the value \"{value}\".", log);
    }

    [Theory]
    [InlineData("MemberName", "MatrixValues.Matrix")]
    [InlineData("float", "2.5")]
    [InlineData("float4", "float4(1, 0, 0, 1)")]
    public void AValueOfItsTypeCompiles(string type, string value)
    {
        var (ok, log) = Mix("KeyValue", type, value);
        Assert.True(ok, log);
    }

    private (bool ok, string log) Mix(string name, string type, string genericValue)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "MatrixValues.sdsl"), """
            shader MatrixValues
            {
                stage float4x4 Matrix;
                stage float Scale;
            }
            """);
        File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), $$"""
            shader {{name}}<{{type}} Name> : ComputeShaderBase, MatrixValues
            {
                RWBuffer<float4> Out;
                float4 Use(float4x4 value) { return mul(float4(1, 0, 0, 1), value); }
                float4 Use(float4 value) { return value; }
                float4 Use(float value) { return value; }
                override void Compute() { Out[0] = Use(Name); }
            }
            """);

        var loader = new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL");
        var source = new ShaderMixinSource { Mixins = { new ShaderClassSource(name, genericValue) } };

        var log = new LoggerResult();
        var ok = new ShaderMixer(loader).MergeSDSL(source, new ShaderMixer.Options(true), log, out _, out _, out _, out _);

        return (ok, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
    }
}
