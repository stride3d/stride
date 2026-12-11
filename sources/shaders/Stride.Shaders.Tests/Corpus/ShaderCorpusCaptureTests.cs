// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.IO;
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
            var entry = ShaderCorpusEntry.FromJson(File.ReadAllText(Assert.Single(Directory.EnumerateFiles(temp.FullName, "*.json"))));
            Assert.Equal(new SortedDictionary<string, string> { ["CorpusMemoryBase"] = baseCode, ["CorpusMemoryFill"] = fillCode }, entry.Classes);
            var withoutClasses = new ShaderCorpusEntry(entry.EffectName, entry.Profile, entry.Mixin);
            Assert.NotEqual(withoutClasses.Hash, entry.Hash);
            Assert.Equal(entry.Hash, ShaderCorpusEntry.FromJson(ShaderCorpusEntry.ToJson(entry)).Hash);
        }
        finally
        {
            ShaderCorpusCapture.Disable();
            temp.Delete(recursive: true);
        }
    }
}
