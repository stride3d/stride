// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using Silk.NET.SPIRV;
using Silk.NET.SPIRV.Cross;
using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Tools;
using Spv = Stride.Shaders.Spirv.Tools.Spv;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Conversions to and from double. They are not render tests: a Vulkan device doesn't have to support 64-bit floats.
/// </summary>
public class DoubleConversionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DoubleConvertsToAndFromOtherScalars(bool vulkan)
    {
        var mixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/CompilerTests"));
        mixer.ShaderLoader.LoadExternalBuffer("DoubleConversions", [], out _, out _, out _);
        var log = new LoggerResult();
        var options = vulkan
            ? new ShaderMixer.Options(ResourcesRegisterSeparate: false, StripGoogleUserType: true, Direct3DStructuredBufferLayout: true)
            : new ShaderMixer.Options(ResourcesRegisterSeparate: true);
        Assert.True(mixer.MergeSDSL(new ShaderClassSource("DoubleConversions"), options, log, out var bytecode, out _, out _, out _),
            string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

        var validation = Spv.ValidateBinary(bytecode, targetVulkan: vulkan);
        Assert.True(validation.IsValid, validation.Output);

        if (vulkan)
            return;

        SpirvCrossSupport.SkipUnlessAvailable();
        FxcSupport.SkipUnlessAvailable();
        var legalized = SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(bytecode.ToArray()));
        var translator = new SpirvTranslator(legalized.AsMemory());
        var pixel = translator.GetEntryPoints().First(x => x.ExecutionModel == ExecutionModel.Fragment);
        var hlsl = translator.Translate(Backend.Hlsl, pixel);
        var errors = FxcSupport.Compile(hlsl, "ps_5_0");
        Assert.True(errors is null, errors + Environment.NewLine + hlsl);
    }
}
