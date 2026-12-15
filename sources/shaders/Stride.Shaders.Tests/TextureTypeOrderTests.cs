// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Core.Parsing;
using Stride.Shaders.Spirv.Tools;
using Spv = Stride.Shaders.Spirv.Tools.Spv;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Texture types that differ only by their element type become one image type in the mixer. The parameters of a function type
/// use the image type that stays, whatever their position.
/// </summary>
public class TextureTypeOrderTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-texture-type-order");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("Texture3D<float> a", "Texture2D b, Texture3D c")]
    [InlineData("Texture3D<float> a", "Texture3D c")]
    [InlineData("Texture3D<float> a", "Texture2D b, Texture3D<float> c")]
    public void TexturesOfTheSameImageTypeCompile(string parametersA, string parametersB)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "TextureTypeOrder.sdsl"), $$"""
            shader TextureTypeOrder
            {
                stream float4 ColorTarget : SV_Target0;
                float A({{parametersA}}) { return 0; }
                float4 B({{parametersB}}) { return 0; }
                void PSMain() { streams.ColorTarget = float4(1.0, 0.0, 0.0, 1.0); }
            }
            """);

        Mix("TextureTypeOrder", vulkan: true);
        Mix("TextureTypeOrder", vulkan: false);
    }

    private void Mix(string shaderName, bool vulkan)
    {
        var mixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName));
        mixer.ShaderLoader.LoadExternalBuffer(shaderName, [], out _, out _, out _);
        var log = new LoggerResult();
        var options = vulkan
            ? new ShaderMixer.Options(ResourcesRegisterSeparate: false, StripGoogleUserType: true, Direct3DStructuredBufferLayout: true)
            : new ShaderMixer.Options(ResourcesRegisterSeparate: true);
        Assert.True(mixer.MergeSDSL(new ShaderClassSource(shaderName), options, log, out var bytecode, out _, out _, out _),
            string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
        var validation = Spv.ValidateBinary(bytecode.ToArray(), targetVulkan: vulkan);
        Assert.True(validation.IsValid, validation.Output + Environment.NewLine + Spv.Dis(new SpirvReader(bytecode)));
    }
}
