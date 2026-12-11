// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Stride.Graphics;
using Stride.Shaders.Compiler;

namespace Stride.Shaders.Parsers.Tests.Corpus;

/// <summary>
/// Where the corpus test finds its permutations and their shaders: another corpus file or folder, and shader folders
/// outside the repository (the corpus of an application).
/// </summary>
public class ShaderCorpusSourcesTests
{
    const string FillShader = """
        shader CorpusExternalFill : ComputeShaderBase
        {
            RWBuffer<float> Output;

            override void Compute()
            {
                Output[streams.DispatchThreadId.x] = 1.0f;
            }
        };
        """;

    [Fact]
    public void TheCorpusCanBeAnotherFileOrAFolder()
    {
        Assert.Equal(Path.Combine(ShaderCorpus.CorpusDirectory, "corpus.json"), ShaderCorpus.CorpusPathFrom(null));
        Assert.Equal(Path.Combine(ShaderCorpus.CorpusDirectory, "corpus.json"), ShaderCorpus.CorpusPathFrom(""));
        Assert.Equal(Path.GetFullPath("app/corpus.json"), ShaderCorpus.CorpusPathFrom("app/corpus.json"));
        Assert.Equal(Path.GetFullPath("app/corpus"), ShaderCorpus.CorpusPathFrom("app/corpus"));
    }

    [Fact]
    public void AFolderOfCorpusAndCaptureFilesGivesEachPermutationOnce()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            ShaderCorpusEntry.WriteFile(Path.Combine(temp.FullName, "project.json"), [Entry("CorpusB", "project"), Entry("CorpusA", "project")]);
            var captures = Directory.CreateDirectory(Path.Combine(temp.FullName, "captures", "client"));
            ShaderCorpusEntry.WriteFile(Path.Combine(captures.FullName, "CorpusA.client.json"), [Entry("CorpusA", "client")]);
            File.WriteAllText(Path.Combine(temp.FullName, "notes.txt"), "not a corpus file");

            var entries = ShaderCorpusEntry.Read(temp.FullName);
            Assert.Equal(["CorpusA", "CorpusB"], entries.Select(x => x.EffectName));
            Assert.Equal(["client", "project"], entries[0].Sources);
            Assert.Equal(["project"], entries[1].Sources);
            Assert.Equal(["CorpusA", "CorpusB"], ShaderCorpusEntry.Read(Path.Combine(temp.FullName, "project.json")).Select(x => x.EffectName));

            File.WriteAllText(Path.Combine(captures.FullName, "results.json"), """{ "passed": 3 }""");
            var error = Assert.Throws<InvalidDataException>(() => ShaderCorpusEntry.Read(temp.FullName));
            Assert.Contains("results.json", error.Message);
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        static ShaderCorpusEntry Entry(string className, string source)
        {
            var entry = new ShaderCorpusEntry(className, GraphicsProfile.Level_11_0, new ShaderMixinSource { Mixins = { new ShaderClassSource(className) } });
            entry.Sources.Add(source);
            return entry;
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

    [Fact]
    public void ExternalShaderRootsAreNamedByTheirFolder()
    {
        var temp = Path.GetTempPath();
        var roots = ShaderCorpus.ParseExternalShaderRoots(string.Join(Path.PathSeparator, Path.Combine(temp, "a", "shaders"), " ", Path.Combine(temp, "b", "shaders") + Path.DirectorySeparatorChar, Path.Combine(temp, "c")));
        Assert.Equal([Path.Combine(temp, "a", "shaders"), Path.Combine(temp, "b", "shaders"), Path.Combine(temp, "c")], roots.Select(x => x.Path));
        Assert.Equal(["@shaders", "@shaders.2", "@c"], roots.Select(x => x.Name));
        Assert.Empty(ShaderCorpus.ParseExternalShaderRoots(null));
    }

    [Fact]
    public void AnEntryCompilesWithShadersOfAnExternalRootAndReportsTheirLines()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var shaderFolder = Path.Combine(temp.FullName, "shaders", "compute");
            Directory.CreateDirectory(shaderFolder);
            File.WriteAllText(Path.Combine(shaderFolder, "CorpusExternalFill.sdsl"), FillShader);
            var roots = ShaderCorpus.ParseExternalShaderRoots(Path.Combine(temp.FullName, "shaders"));

            var corpusFile = Path.Combine(temp.FullName, "corpus.json");
            ShaderCorpusEntry.WriteFile(corpusFile, [new ShaderCorpusEntry("CorpusExternalFill", GraphicsProfile.Level_11_0, new ShaderMixinSource { Mixins = { new ShaderClassSource("CorpusExternalFill") } })]);
            var item = CorpusItem.FromEntry(Assert.Single(ShaderCorpusEntry.ReadFile(corpusFile)));

            var result = ShaderCorpus.Compile(item, GraphicsPlatform.Vulkan, ShaderCorpus.CreateLoader(roots));
            Assert.Null(result.Error);

            // The external class has locations under the name of its root, the engine's under their repository path
            var usedFiles = new ConcurrentDictionary<string, byte>();
            var locations = ShaderCorpusTests.LocationsText(result.StrictLocations!, usedFiles, roots);
            Assert.Contains("@shaders/compute/CorpusExternalFill.sdsl", usedFiles.Keys);
            Assert.Contains(usedFiles.Keys, x => x.EndsWith("/ComputeShaderBase.sdsl", StringComparison.Ordinal) && !x.StartsWith('@'));
            var lines = locations.Split('\n');
            var header = lines[..Array.IndexOf(lines, "")];
            var external = Array.IndexOf(header, "@shaders/compute/CorpusExternalFill.sdsl");
            Assert.Contains($"{external}:7", lines[header.Length..]); // the line that writes Output
            Assert.Equal(Path.Combine(shaderFolder, "CorpusExternalFill.sdsl"), Path.GetFullPath(ShaderCorpus.SourcePath("@shaders/compute/CorpusExternalFill.sdsl", roots)));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // A class registered in memory, inheriting another one and an engine file; two entries hold different code under the
    // same names
    static CorpusItem EntryWithClasses(string value) => CorpusItem.FromEntry(new ShaderCorpusEntry("CorpusMemoryEffect", GraphicsProfile.Level_11_0,
        new ShaderMixinSource { Mixins = { new ShaderClassSource("CorpusMemoryFill") } },
        new Dictionary<string, string>
        {
            ["CorpusMemoryBase"] = $"shader CorpusMemoryBase : ComputeShaderBase\n{{\n    RWBuffer<float> Output;\n    float Value()\n    {{\n        return {value};\n    }}\n}};\n",
            ["CorpusMemoryFill"] = "shader CorpusMemoryFill : CorpusMemoryBase\n{\n    override void Compute()\n    {\n        Output[0] = Value();\n    }\n};\n",
        }));

    // A class given as code in the tree (ShaderClassString); two entries give different code under the same name
    static CorpusItem EntryWithClassString(string value) => CorpusItem.FromEntry(new ShaderCorpusEntry("CorpusStringEffect", GraphicsProfile.Level_11_0,
        new ShaderMixinSource { Mixins = { new ShaderClassString("CorpusStringFill", $"shader CorpusStringFill : ComputeShaderBase\n{{\n    RWBuffer<float> Output;\n    override void Compute()\n    {{\n        Output[0] = {value};\n    }}\n}};\n") } }));

    [Fact]
    public void AnEntryCompilesTheShaderClassStringsOfItsTree()
    {
        var loader = ShaderCorpus.CreateLoader([]);
        var one = ShaderCorpus.Compile(EntryWithClassString("1.0f"), GraphicsPlatform.Vulkan, loader);
        var two = ShaderCorpus.Compile(EntryWithClassString("2.0f"), GraphicsPlatform.Vulkan, loader);
        Assert.Null(one.Error);
        Assert.Null(two.Error);
        Assert.NotEqual(one.Strict, two.Strict);
    }

    [Fact]
    public void AnEntryCompilesTheClassesItHolds()
    {
        var loader = ShaderCorpus.CreateLoader([]);
        var one = ShaderCorpus.Compile(EntryWithClasses("1.0f"), GraphicsPlatform.Vulkan, loader);
        var two = ShaderCorpus.Compile(EntryWithClasses("2.0f"), GraphicsPlatform.Vulkan, loader);
        Assert.Null(one.Error);
        Assert.Null(two.Error);
        Assert.NotEqual(one.Strict, two.Strict);

        // The classes stay with their entry: one that doesn't hold them doesn't find them
        var without = ShaderCorpus.Compile(new CorpusItem("CorpusMemoryEffect.without", "CorpusMemoryEffect", GraphicsProfile.Level_11_0, null,
            () => new ShaderMixinSource { Mixins = { new ShaderClassSource("CorpusMemoryFill") } }), GraphicsPlatform.Vulkan, loader);
        Assert.NotNull(without.Error);

        // Their lines have locations, under the hash of their code, and the reports find their text
        var usedFiles = new ConcurrentDictionary<string, byte>();
        ShaderCorpusTests.LocationsText(two.StrictLocations!, usedFiles, []);
        var fill = Assert.Single(usedFiles.Keys, x => x.EndsWith("/CorpusMemoryFill.sdsl", StringComparison.Ordinal));
        Assert.StartsWith("@entry/", fill);
        var baseClass = Assert.Single(usedFiles.Keys, x => x.EndsWith("/CorpusMemoryBase.sdsl", StringComparison.Ordinal));
        Assert.Contains("return 2.0f;", ShaderCorpus.EntryClassText(baseClass));
    }
}
