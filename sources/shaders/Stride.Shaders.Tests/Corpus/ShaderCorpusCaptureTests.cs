// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Security.Cryptography;
using System.Text;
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
            var captured = Assert.Single(ShaderCorpusEntry.ReadFile(file));
            Assert.Equal(shader, captured.EffectName);
            Assert.Equal(GraphicsProfile.Level_11_0, captured.Profile);
            Assert.Empty(captured.Mixin.Macros);
            Assert.Contains(ShaderCorpusEntry.StrideUpgrader, captured.Versions.Keys);
            Assert.DoesNotContain("CaptureTestPlugin", captured.Versions.Keys);
            Assert.False(Directory.Exists(fromEnvironment));

            ShaderCorpusCapture.Enable();
            ShaderCorpusCapture.SetVersion("CaptureTestPlugin", "1.2.3");
            ShaderCorpusCapture.WithoutRecording(Compile);
            Assert.False(Directory.Exists(fromEnvironment));
            Compile();
            var environmentCapture = Assert.Single(Directory.EnumerateFiles(fromEnvironment, "*.json"));
            Assert.Equal("1.2.3", Assert.Single(ShaderCorpusEntry.ReadFile(environmentCapture)).Versions["CaptureTestPlugin"]);

            ShaderCorpusCapture.Disable();
            File.Delete(environmentCapture);
            Compile();
            Assert.Empty(Directory.EnumerateFiles(fromEnvironment, "*.json"));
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

    [Fact]
    public void AFileNamesItsFormatAndEachEntryItsVersionsOutsideItsHash()
    {
        // The id is the hash of the compact entry, without its versions and sources
        const string compactEntry = """{"effect":"CorpusA","profile":"Level_11_0","mixin":{"mixins":["CorpusA"]}}""";
        ShaderCorpusEntry Entry(params (string Upgrader, string Version)[] versions)
        {
            var entry = new ShaderCorpusEntry("CorpusA", GraphicsProfile.Level_11_0, new ShaderMixinSource { Mixins = { new ShaderClassSource("CorpusA") } });
            entry.Versions.Clear();
            foreach (var (upgrader, version) in versions)
                entry.Versions.Add(upgrader, version);
            return entry;
        }

        var entry = new ShaderCorpusEntry("CorpusA", GraphicsProfile.Level_11_0, new ShaderMixinSource { Mixins = { new ShaderClassSource("CorpusA") } });
        var strideVersion = Assert.Single(entry.Versions, x => x.Key == ShaderCorpusEntry.StrideUpgrader).Value;
        Assert.True(Version.TryParse(strideVersion, out _), strideVersion);
        entry.Versions.Add("Plugin", "2.1.0");
        entry.Sources.Add("test");
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(compactEntry))).ToLowerInvariant(), entry.Hash);

        var json = ShaderCorpusEntry.ToJson([entry]);
        Assert.StartsWith($"{{\n  \"format\": {ShaderCorpusEntry.CurrentFormat},\n  \"entries\": [\n", json);
        var read = Assert.Single(ShaderCorpusEntry.FromJson(json));
        Assert.Equal(entry.Versions, read.Versions);
        Assert.Equal(entry.Hash, read.Hash);

        // Format 0 has no header: an array of entries (a corpus file) or one entry (a capture file)
        var old = Assert.Single(ShaderCorpusEntry.FromJson(compactEntry));
        Assert.Empty(old.Versions);
        Assert.Equal(entry.Hash, old.Hash);
        Assert.Equal(entry.Hash, Assert.Single(ShaderCorpusEntry.FromJson($"[{compactEntry}]")).Hash);
        Assert.DoesNotContain("\"versions\"", ShaderCorpusEntry.ToJson([old]));

        var newer = $$"""{ "format": {{ShaderCorpusEntry.CurrentFormat + 1}}, "entries": [] }""";
        Assert.Throws<InvalidDataException>(() => ShaderCorpusEntry.FromJson(newer));

        // The same permutation captured by several versions keeps the newest of each upgrader
        var merged = Entry(("Stride", "4.4.4"));
        merged.Merge(Entry(("Stride", "4.6.0"), ("Plugin", "1.0.0")));
        merged.Merge(Entry(("Stride", "4.5.11"), ("Plugin", "2.0.0")));
        merged.Merge(Entry());
        Assert.Equal(["Plugin=2.0.0", "Stride=4.6.0"], merged.Versions.Select(x => $"{x.Key}={x.Value}"));

        var other = new ShaderCorpusEntry("CorpusB", GraphicsProfile.Level_11_0, new ShaderMixinSource { Mixins = { new ShaderClassSource("CorpusB") } });
        Assert.Throws<ArgumentException>(() => merged.Merge(other));
    }

    [Fact]
    public void ShortListsAndObjectsWithoutObjectsTakeOneLine()
    {
        var root = new ShaderMixinSource { Mixins = { new ShaderClassSource("ComputeOrder") } };
        var computes = new ShaderArraySource();
        computes.Add(new ShaderClassSource("Shader_959301778"));
        root.Compositions.Add("Computes", computes);
        var mixin = new ShaderMixinSource { Mixins = { new ShaderClassSource("ComputeShaderBase"), new ShaderClassSource("ComputeFXGraph") } };
        mixin.Compositions.Add("Root", root);
        foreach (var axis in "XYZ")
            mixin.Macros.Add(new ShaderMacro($"ThreadNumber{axis}", "8"));
        var code = new string('x', 100);
        var entry = new ShaderCorpusEntry("ComputeFXEffect", GraphicsProfile.Level_11_0, mixin, [KeyValuePair.Create("Shader_959301778", code)]);
        entry.Versions[ShaderCorpusEntry.StrideUpgrader] = "4.4.4";
        entry.Sources.Add("vvvv/HowTo Fluid Simulation");

        var expected = $$"""
            {
              "format": {{ShaderCorpusEntry.CurrentFormat}},
              "entries": [
                {
                  "versions": { "Stride": "4.4.4" },
                  "effect": "ComputeFXEffect",
                  "profile": "Level_11_0",
                  "sources": ["vvvv/HowTo Fluid Simulation"],
                  "mixin": {
                    "mixins": ["ComputeShaderBase", "ComputeFXGraph"],
                    "compositions": {
                      "Root": {
                        "mixins": ["ComputeOrder"],
                        "compositions": { "Computes": ["Shader_959301778"] }
                      }
                    },
                    "macros": [["ThreadNumberX", "8"], ["ThreadNumberY", "8"], ["ThreadNumberZ", "8"]]
                  },
                  "classes": {
                    "Shader_959301778": "{{code}}"
                  }
                }
              ]
            }

            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), ShaderCorpusEntry.ToJson([entry]));
    }
}
