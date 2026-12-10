// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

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
        var mixin = new ShaderMixinSource { Name = "CaptureTest", Mixins = { new ShaderClassSource("ShaderBase") } };
        var parameters = new EffectCompilerParameters { Profile = GraphicsProfile.Level_11_0 };

        try
        {
            Environment.SetEnvironmentVariable(variable, fromEnvironment);
            ShaderCorpusCapture.Record(mixin, parameters);
            Assert.False(Directory.Exists(fromEnvironment));

            ShaderCorpusCapture.Enable(explicitDirectory);
            ShaderCorpusCapture.Record(mixin, parameters);
            var file = Assert.Single(Directory.EnumerateFiles(explicitDirectory, "*.json"));
            Assert.Equal(mixin.Name, ShaderCorpusEntry.FromJson(File.ReadAllText(file)).EffectName);
            Assert.False(Directory.Exists(fromEnvironment));

            ShaderCorpusCapture.Enable();
            ShaderCorpusCapture.Record(mixin, parameters);
            Assert.Single(Directory.EnumerateFiles(fromEnvironment, "*.json"));

            ShaderCorpusCapture.Disable();
            mixin.Name = "AnotherEffect";
            ShaderCorpusCapture.Record(mixin, parameters);
            Assert.Single(Directory.EnumerateFiles(fromEnvironment, "*.json"));
        }
        finally
        {
            ShaderCorpusCapture.Disable();
            Environment.SetEnvironmentVariable(variable, original);
            temp.Delete(recursive: true);
        }
    }
}
