// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// The initial value of a static is computed when an entry point starts. It reads constants, members, the statics declared before
/// it, and calls intrinsics and the methods of shaders that its shader doesn't inherit, which read only what is set before it too
/// (SDSL0321). It changes nothing, reads no stream and does nothing that only a pixel shader does, nor do the methods it calls
/// (SDSL0322). The values it reads are checked by the render tests <c>StaticFromMember</c>, <c>StaticFromCBuffer</c> and
/// <c>StaticFromMemberInCompositions</c>.
/// </summary>
public class StaticInitializerTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-shader-static-initializers");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private const string Base = """
        namespace Stride.Shaders.Tests;

        shader StaticInitializerBase
        {
            float BaseMember;
            static float BaseStatic = BaseMember * 2;

            float BaseMethod() { return BaseMember; }
        };
        """;

    private const string Helpers = """
        namespace Stride.Shaders.Tests;

        shader StaticInitializerHelpers
        {
            stream float Depth;
            static float Counter;
            static float Two = 2;

            static float Twice(float value) { return value * Two; }
            static float Increment() { Counter += 1; return Counter; }
            static float Split(float value, out float rest) { rest = value; return value; }
            static float ReadDepth() { return streams.Depth; }
            static float Slope(float value) { return ddx(value); }
        };
        """;

    private const string Override = """
        namespace Stride.Shaders.Tests;

        shader StaticInitializerOverride : StaticInitializerHelpers
        {
            static float Later = 3;

            override static float Twice(float value) { return value * Later; }
        };
        """;

    private const string Composed = """
        namespace Stride.Shaders.Tests;

        shader StaticInitializerComposed
        {
            float Compute() { return 1; }
        };
        """;

    [Fact]
    public void ReadsMembersEarlierStaticsAndCallsMethodsOfOtherShaders()
    {
        var (ok, log) = Mix("""
            Texture2D Map;
            SamplerState Sampler;
            static float Scaled = Scale * BaseStatic;
            static float R = Scaled + StaticInitializerHelpers.Twice(X) + max(Offset, 0) + Map.SampleLevel(Sampler, float2(0, 0), 0).x;
            cbuffer PerDraw
            {
                float Scale;
                float Offset;
            };
            """);
        Assert.True(ok, log);
    }

    [Theory]
    [InlineData("static float R = Later; static float Later = X;", "Later", "reads static Later, which is set after it, in the order of declaration")]
    [InlineData("static float R = R + X;", "R + X", "reads itself")]
    [InlineData("static float R = Compute();", "Compute()", "calls Compute, which a shader can override")]
    [InlineData("static float R = this.Compute();", "this.Compute()", "calls Compute, which a shader can override")]
    [InlineData("static float R = BaseMethod();", "BaseMethod()", "calls BaseMethod, which a shader can override")]
    [InlineData("static float R = StaticInitializerBase.BaseMethod();", "StaticInitializerBase.BaseMethod()", "calls BaseMethod, which a shader can override")]
    [InlineData("compose StaticInitializerComposed Comp; static float R = Comp.Compute();", "Comp.Compute()", "reads composition Comp")]
    [InlineData("static float R = streams.ColorTarget.x;", "streams.ColorTarget.x", "reads streams")]
    public void ReadsOnlyWhatIsSetBefore(string members, string value, string reason)
    {
        var (ok, log) = Mix(members);
        Assert.False(ok);
        Assert.Contains($"SDSL0321: The initial value of static R ({value}) {reason}. It can read constants, members, and the statics declared before it, and call intrinsics and the methods of a shader that StaticInitializer doesn't inherit.", log);
    }

    [Fact]
    public void OverrideReadsOnlyWhatIsSetBefore()
    {
        var (ok, log) = Mix("static float R = StaticInitializerHelpers.Twice(X);", "StaticInitializer", "StaticInitializerOverride");
        Assert.False(ok);
        Assert.Contains("StaticInitializerOverride.sdsl(7,5): SDSL0321: The initial value of static R calls Twice, which reads static Later before it is set.", log);
    }

    [Theory]
    [InlineData("static float R = ddx(X);", "computes a screen-space derivative (ddx, ddy or fwidth)")]
    [InlineData("static float R = StaticInitializerHelpers.Increment();", "calls Increment, which writes Counter")]
    [InlineData("static float Other; static float R = StaticInitializerHelpers.Split(X, Other);", "writes Other")]
    [InlineData("static float R = StaticInitializerHelpers.ReadDepth();", "calls ReadDepth, which reads streams")]
    [InlineData("static float R = StaticInitializerHelpers.Slope(X);", "calls Slope, which computes a screen-space derivative (ddx, ddy or fwidth)")]
    public void ChangesNothingAndRunsInAnyStage(string members, string reason)
    {
        var (ok, log) = Mix(members);
        Assert.False(ok);
        Assert.Contains($"SDSL0322: The initial value of static R {reason}. It can't write members, statics or buffers, read streams, or do what only a pixel shader does.", log);
    }

    [Fact]
    public void ErrorOfTheInitialValueIsAtItsDeclaration()
    {
        var (_, log) = Mix("static float R = ddx(X);");
        Assert.Contains("StaticInitializer.sdsl(8,5): SDSL0322:", log);
    }

    [Fact]
    public void ConstantFromMemberIsAnError()
    {
        var (ok, log) = Mix("static const float R = X;");
        Assert.False(ok);
        Assert.Contains("SDSL0323: The value of constant R (X) is not a compile-time constant. To compute it when the shader runs, declare it static without const (static float R = X;).", log);
    }

    private (bool ok, string log) Mix(string members) => Mix(members, "StaticInitializer");

    private (bool ok, string log) Mix(string members, params string[] mixins)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "StaticInitializerBase.sdsl"), Base);
        File.WriteAllText(Path.Combine(sourceDir.FullName, "StaticInitializerHelpers.sdsl"), Helpers);
        File.WriteAllText(Path.Combine(sourceDir.FullName, "StaticInitializerOverride.sdsl"), Override);
        File.WriteAllText(Path.Combine(sourceDir.FullName, "StaticInitializerComposed.sdsl"), Composed);
        File.WriteAllText(Path.Combine(sourceDir.FullName, "StaticInitializer.sdsl"), $$"""
            namespace Stride.Shaders.Tests;

            shader StaticInitializer : StaticInitializerBase
            {
                stream float4 ColorTarget : SV_Target0;
                float X;

                {{members}}

                float Compute() { return X; }

                void PSMain() { streams.ColorTarget = float4(R, R, R, R); }
            };
            """);

        var source = new ShaderMixinSource();
        source.Mixins.AddRange(mixins.Select(x => new ShaderClassSource(x)));
        var log = new LoggerResult();
        bool ok;
        try
        {
            ok = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"))
                .MergeSDSL(source, new ShaderMixer.Options(true), log, out _, out _, out _, out _);
        }
        catch (InvalidOperationException e)
        {
            // A shader that doesn't compile stops the mixer with its errors
            return (false, e.Message);
        }

        return (ok, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
    }
}
