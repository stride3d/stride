// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.IO;
using Stride.Graphics;
using Stride.Shaders.Compiler;

namespace Stride.Shaders.Parsers.Tests.Corpus;

[CollectionDefinition("Shader corpus capture", DisableParallelization = true)]
public class ShaderCorpusCaptureCollection { }

[Collection("Shader corpus capture")]
public class ShaderCorpusCaptureTests
{
    [Fact]
    public void TheGameControlsWhetherAndWhereToCapture()
    {
        const string variable = "STRIDE_SHADER_CORPUS_CAPTURE";
        var original = Environment.GetEnvironmentVariable(variable);
        var temp = Directory.CreateTempSubdirectory();
        var fromEnvironment = Path.Combine(temp.FullName, "environment");
        var explicitDirectory = Path.Combine(temp.FullName, "explicit");
        const string shader = "BackgroundShader";
        var mixin = new ShaderMixinSource { Name = shader, Mixins = { new ShaderClassSource(shader) } };
        var parameters = new CompilerParameters
        {
            EffectParameters = EffectCompilerParameters.Default with { Platform = GraphicsPlatform.Vulkan, Profile = GraphicsProfile.Level_11_0 },
        };
        using var provider = new FileSystemProvider($"/corpus-{Guid.NewGuid():N}", AppContext.BaseDirectory);
        using var compiler = new EffectCompiler(provider);
        compiler.SourceDirectories.Add("assets/Stride/SDSL");

        EffectBytecode Compile()
        {
            var result = compiler.Compile(mixin, parameters).Bytecode.WaitForResult();
            Assert.False(result.CompilationLog.HasErrors, string.Join(Environment.NewLine, result.CompilationLog.Messages.Select(message => message.Text)));
            return Assert.IsType<EffectBytecode>(result.Bytecode);
        }

        try
        {
            Environment.SetEnvironmentVariable(variable, fromEnvironment);
            Compile();
            Assert.False(Directory.Exists(fromEnvironment));

            ShaderCorpusCapture.Enable(explicitDirectory);
            Compile();
            var file = Assert.Single(Directory.EnumerateFiles(explicitDirectory, "*.json"));
            var captured = ShaderCorpusEntry.FromJson(File.ReadAllText(file));
            Assert.Equal(shader, captured.EffectName);
            Assert.Equal(GraphicsProfile.Level_11_0, captured.Profile);
            Assert.Empty(captured.Mixin.Macros);
            Assert.False(Directory.Exists(fromEnvironment));

            ShaderCorpusCapture.Enable();
            ShaderCorpusCapture.WithoutRecording(Compile);
            Assert.False(Directory.Exists(fromEnvironment));
            Compile();
            var environmentCapture = Assert.Single(Directory.EnumerateFiles(fromEnvironment, "*.json"));

            ShaderCorpusCapture.Disable();
            File.Delete(environmentCapture);
            Compile();
            Assert.Empty(Directory.EnumerateFiles(fromEnvironment, "*.json"));
        }
        finally
        {
            ShaderCorpusCapture.Disable();
            Environment.SetEnvironmentVariable(variable, original);
            temp.Delete(recursive: true);
        }
    }
}
