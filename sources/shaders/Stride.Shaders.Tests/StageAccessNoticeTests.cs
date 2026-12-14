// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A stage method that reads instance state gets a notice: its shader is fully imported in a composition.
/// Stage cbuffer members, constants and streams are no instance state.
/// </summary>
public class StageAccessNoticeTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-shader-stage-notice");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void OnlyNonStageStateGetsANotice()
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "NoticeBase.sdsl"), """
            shader NoticeBase
            {
                cbuffer PerView { stage float4 Tint; };
                cbuffer PerMaterial { float Gain; };
                static const float Half = 0.5;
                stream float Shine;
            };
            """);
        File.WriteAllText(Path.Combine(sourceDir.FullName, "NoticeChild.sdsl"), """
            shader NoticeChild : NoticeBase
            {
                cbuffer PerDraw { stage float OwnScale; };
                static const float OwnHalf = 0.5;
                stage float4 Shade() { return Tint * Half * NoticeBase.Half * OwnScale * OwnHalf; }
                stage float Boost() { return Gain; }
                stage float Glow() { return streams.Shine; }
            };
            """);
        var log = new LoggerResult();
        var loader = new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL") { Log = log };

        loader.LoadExternalBuffer("NoticeChild", [], out _, out _, out _);

        var notice = Assert.Single(log.Messages).Text;
        Assert.Contains("Stage method 'NoticeChild.Boost' references non-stage variable 'NoticeBase.Gain'.", notice);
    }

    // The flag reaches the bytecode, where the mixer reads it to import the shader fully at the root
    [Theory]
    [InlineData("float Twice(float x) { return x * 2.0; }", "float y = Twice(x); return y;", true)]
    [InlineData("cbuffer PerMaterial { float Gain; };", "return x * Gain;", true)]
    [InlineData("float Gain;", "return x * Gain;", true)]
    [InlineData("SamplerState Sampler; Texture2D Map;", "return Map.SampleLevel(Sampler, float2(x, x), 0).r;", true)]
    [InlineData("stage float Gain;", "return x * Gain;", false)]
    [InlineData("cbuffer PerView { stage float Gain; };", "return x * Gain;", false)]
    [InlineData("static const float Half = 0.5;", "return x * Half;", false)]
    [InlineData("stream float Value;", "streams.Value = x; return streams.Value;", false)]
    [InlineData("", "float y = x; return y;", false)]
    public void StageMethodUsingOwnNonStageMemberIsFlagged(string members, string body, bool referencesNonStage)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "OwnMemberShader.sdsl"), $$"""
            shader OwnMemberShader
            {
                {{members}}
                stage float Get(float x) { {{body}} }
            };
            """);
        var log = new LoggerResult();
        var loader = new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL") { Log = log };

        Assert.True(loader.LoadExternalBuffer("OwnMemberShader", [], out var buffer, out _, out _), string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

        var flagged = false;
        foreach (var i in buffer.Buffer)
        {
            if (i.Op == Stride.Shaders.Spirv.Specification.Op.OpFunctionMetadataSDSL && (Stride.Shaders.Spirv.Core.OpFunctionMetadataSDSL)i is { } metadata
                && metadata.Flags.HasFlag(Stride.Shaders.Spirv.Specification.FunctionFlagsMask.Stage))
                flagged = metadata.Flags.HasFlag(Stride.Shaders.Spirv.Specification.FunctionFlagsMask.ReferencesNonStage);
        }
        Assert.Equal(referencesNonStage, flagged);
    }
}
