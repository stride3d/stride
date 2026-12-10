// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Packaging.Tests;

/// <summary>
/// A game with an effect of its own and an effect log is built by <c>dotnet build</c>, which compiles the log. Between its
/// builds the game changes what its <c>.sdfx</c> mixes, and the compiled effect follows.
/// </summary>
public class EffectLogPackagingTests(ITestOutputHelper output) : IDisposable
{
    private readonly string caseDir = Path.Combine(Path.GetTempPath(), "stride-packaging-tests", $"effect-log-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(caseDir))
            Directory.Delete(caseDir, recursive: true);
    }

    private string GameDir => Path.Combine(caseDir, "ShaderGame");

    private string EffectFile => Path.Combine(GameDir, "ShaderGame.Game", "Assets", "GameEffect.sdfx");

    private string Build(string version)
    {
        var result = ConsumerBuild.Run(Path.Combine(GameDir, "ShaderGame.csproj"), GameDir, output, timeoutMin: 10, $"-p:StrideEngineVersion={version}");
        Assert.True(result.ExitCode == 0, $"The game should build (exit {result.ExitCode}).");
        return CompiledEffect();
    }

    // The id of a compiled effect is a hash of what it mixes, and the game finds its bytecode by this id
    private string CompiledEffect()
    {
        var dbDir = Path.Combine(GameDir, "obj", "stride", "assetbuild", "data", "db");
        var index = Directory.GetFiles(dbDir, "index.ShaderGame.*").Single(x => !x.EndsWith(".closure", StringComparison.Ordinal));
        return File.ReadAllLines(index).Single(x => x.StartsWith("__shaders_bytecode__/", StringComparison.Ordinal));
    }

    [Fact]
    public void TheCompiledEffectFollowsAnEditOfItsSdfx()
    {
        var version = TestEnvironment.ResolveStrideVersion();
        TestEnvironment.CopyDirectory(Path.Combine(TestEnvironment.FixturesDir(), "ShaderGame"), GameDir);
        NuGetConsumerFeed.WriteStrictNuGetConfig(GameDir);
        var effect = File.ReadAllText(EffectFile);

        var plain = Build(version);

        // An edit that keeps what the effect mixes keeps its compiled effect: the asset compiler finds the same hash
        File.WriteAllText(EffectFile, effect.Replace("mixin GameColor;", "// Only a comment\n        mixin GameColor;"));
        Assert.Equal(plain, Build(version));

        File.WriteAllText(EffectFile, effect.Replace("mixin GameColor;", "mixin GameColor;\n        mixin GameTint;"));
        Assert.NotEqual(plain, Build(version));

        // Back to the first effect: the build finds its result in the cache
        File.WriteAllText(EffectFile, effect);
        Assert.Equal(plain, Build(version));
    }
}
