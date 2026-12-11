// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using Stride.Graphics;
using Stride.Shaders.Compiler;

namespace Stride.Shaders.Parsers.Tests.Corpus;

/// <summary>
/// Where the corpus test finds its permutations and their shaders: another corpus file and shader folders outside the
/// repository (the corpus of an application).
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
    public void TheCorpusFileCanBeAnotherOne()
    {
        Assert.Equal(Path.Combine(ShaderCorpus.CorpusDirectory, "corpus.json"), ShaderCorpus.CorpusFileFrom(null));
        Assert.Equal(Path.Combine(ShaderCorpus.CorpusDirectory, "corpus.json"), ShaderCorpus.CorpusFileFrom(""));
        Assert.Equal(Path.GetFullPath("app/corpus.json"), ShaderCorpus.CorpusFileFrom("app/corpus.json"));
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
}
