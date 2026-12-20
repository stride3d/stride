// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Storage;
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
            var captured = Assert.Single(ShaderCorpusEntry.ReadFile(file));
            Assert.Equal(mixin.Name, captured.EffectName);
            Assert.Contains(ShaderCorpusEntry.StrideUpgrader, captured.Versions.Keys);
            Assert.DoesNotContain("CaptureTestPlugin", captured.Versions.Keys);
            Assert.False(Directory.Exists(fromEnvironment));

            ShaderCorpusCapture.Enable();
            ShaderCorpusCapture.SetVersion("CaptureTestPlugin", "1.2.3");
            ShaderCorpusCapture.Record(mixin, parameters);
            var withPlugin = Assert.Single(ShaderCorpusEntry.ReadFile(Assert.Single(Directory.EnumerateFiles(fromEnvironment, "*.json"))));
            Assert.Equal("1.2.3", withPlugin.Versions["CaptureTestPlugin"]);

            ShaderCorpusCapture.Disable();
            mixin.Name = "AnotherEffect";
            ShaderCorpusCapture.Record(mixin, parameters);
            Assert.Single(Directory.EnumerateFiles(fromEnvironment, "*.json"));
        }
        finally
        {
            ShaderCorpusCapture.Disable();
            ShaderCorpusCapture.SetVersion("CaptureTestPlugin", null);
            Environment.SetEnvironmentVariable(variable, original);
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ThePermutationTakesTheSourceOfEveryCompilerThatCompilesIt()
    {
        const string code = "shader CorpusSourceFill { RWBuffer<float> Output; [numthreads(1, 1, 1)] void CSMain() { Output[0] = 1.0f; } };";
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            ShaderCorpusCapture.Enable(temp.FullName);
            // One compiler per application, as a host that runs several applications in one process sets them up
            Compile("AppA", "SharedEffect");
            Compile("AppB", "SharedEffect");
            Compile("AppB", "OwnEffect");
            Compile("AppA", "SharedEffect");

            Assert.Equal(3, Directory.EnumerateFiles(temp.FullName, "*.json").Count());
            var sources = ShaderCorpusEntry.Read(temp.FullName).ToDictionary(entry => entry.EffectName, entry => entry.Sources.ToArray());
            Assert.Equal(["AppA", "AppB"], sources["SharedEffect"]);
            Assert.Equal(["AppB"], sources["OwnEffect"]);
        }
        finally
        {
            ShaderCorpusCapture.Disable();
            temp.Delete(recursive: true);
        }

        static void Compile(string source, string effectName)
        {
            var compiler = new EffectCompiler(null!);
            compiler.GetFileShaderLoader().SourceManager.AddShaderSource("CorpusSourceFill", code, "CorpusSourceFill.sdsl");
            using var chain = new EffectCompilerChain(compiler) { ShaderCorpusSource = source };
            var parameters = new CompilerParameters();
            parameters.EffectParameters.Platform = GraphicsPlatform.Vulkan;
            chain.Compile(new ShaderMixinSource { Name = effectName, Mixins = { new ShaderClassSource("CorpusSourceFill") } }, parameters);
        }
    }

    [Fact]
    public void CaptureKeepsTheCodeOfClassesRegisteredInMemory()
    {
        const string baseCode = "shader CorpusMemoryBase { RWBuffer<float> Output; float Value() { return 1.0f; } };";
        const string fillCode = "shader CorpusMemoryFill : CorpusMemoryBase { [numthreads(1, 1, 1)] void CSMain() { Output[0] = Value(); } };";
        var compiler = new EffectCompiler(null!);
        var sourceManager = compiler.GetFileShaderLoader().SourceManager;
        sourceManager.AddShaderSource("CorpusMemoryBase", baseCode, "CorpusMemoryBase.sdsl");
        sourceManager.AddShaderSource("CorpusMemoryFill", fillCode, "CorpusMemoryFill.sdsl");
        sourceManager.AddShaderSource("CorpusMemoryUnused", "shader CorpusMemoryUnused { };", "CorpusMemoryUnused.sdsl");

        var temp = Directory.CreateTempSubdirectory();
        try
        {
            ShaderCorpusCapture.Enable(temp.FullName);
            // Through a chain, as the effect system compiles: the cache asks the compiler it wraps for the classes
            using var chain = new EffectCompilerChain(compiler);
            var parameters = new CompilerParameters();
            parameters.EffectParameters.Platform = GraphicsPlatform.Vulkan;
            chain.Compile(new ShaderMixinSource { Name = "CorpusMemoryEffect", Mixins = { new ShaderClassSource("CorpusMemoryFill") } }, parameters);

            // The class the tree mixes and the one it inherits, not the unused one; the code is part of the permutation
            var entry = Assert.Single(ShaderCorpusEntry.ReadFile(Assert.Single(Directory.EnumerateFiles(temp.FullName, "*.json"))));
            Assert.Equal(new SortedDictionary<string, string> { ["CorpusMemoryBase"] = baseCode, ["CorpusMemoryFill"] = fillCode }, entry.Classes);
            var withoutClasses = new ShaderCorpusEntry(entry.EffectName, entry.Profile, entry.Mixin);
            Assert.NotEqual(withoutClasses.Hash, entry.Hash);
            Assert.Equal(entry.Hash, Assert.Single(ShaderCorpusEntry.FromJson(ShaderCorpusEntry.ToJson([entry]))).Hash);
        }
        finally
        {
            ShaderCorpusCapture.Disable();
            temp.Delete(recursive: true);
        }
    }
}
