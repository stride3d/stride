// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Spv = Stride.Shaders.Spirv.Tools.Spv;

namespace Stride.Shaders.Parsers.Tests;

public class HalfLiteralTests
{
    [Fact]
    public void HalfSuffixLiteralCompiles()
    {
        var mixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/CompilerTests"));
        mixer.ShaderLoader.LoadExternalBuffer("HalfLiterals", [], out _, out _, out _);
        var log = new LoggerResult();
        var options = new ShaderMixer.Options(ResourcesRegisterSeparate: false, StripGoogleUserType: true, Direct3DStructuredBufferLayout: true);
        Assert.True(mixer.MergeSDSL(new ShaderClassSource("HalfLiterals"), options, log, out var bytecode, out _, out _, out _),
            string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

        var validation = Spv.ValidateBinary(bytecode, targetVulkan: true);
        Assert.True(validation.IsValid, validation.Output);
    }
}
