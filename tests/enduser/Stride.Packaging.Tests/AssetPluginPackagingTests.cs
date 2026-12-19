// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace Stride.Packaging.Tests;

/// <summary>
/// <c>dotnet pack</c> a user-authored asset plugin into a local feed, then <c>dotnet build</c> a
/// consumer game (real shape: executable + .Game library carrying the sdpkg) that PackageReferences
/// it and attaches the plugin's script type in a scene. With the plugin's asset-assembly declaration
/// (stride/&lt;Id&gt;.sdpkg) the type resolves; without it the scene tag fails to resolve.
///
/// The consumer's root assets include a UI page whose default button references engine assets —
/// regression guard for #3258 (bundle packing must resolve assets of a referenced project's package
/// from lock-file-loaded dependencies; a single-project consumer does not reproduce it).
///
/// Namespacing is on by default: the plugin ships a root asset of its own, so the consumer build
/// must compile it under its rooted /StrideAssetPlugin/ URL and resolve its engine-asset
/// references through the plugin package's own dependency closure.
/// </summary>
public class AssetPluginPackagingTests : IDisposable
{
    private readonly ITestOutputHelper output;
    private readonly List<string> caseDirs = [];
    public AssetPluginPackagingTests(ITestOutputHelper output) => this.output = output;

    // xUnit creates an instance per test: its case trees go once the test is done with them
    public void Dispose()
    {
        foreach (var caseDir in caseDirs)
            TestEnvironment.DeleteCaseDirectory(caseDir, output);
    }

    // Warning emitted when a scene references a type whose assembly was not loaded for asset compilation.
    private const string UnresolvedSpinScript = "Unable to resolve tag [!StrideAssetPlugin.SpinScript,StrideAssetPlugin]";

    [Fact]
    public void ConsumerResolvesPluginTypeWhenAssetAssemblyDeclared()
    {
        var (result, consumerDir) = RunCase(declareAssetAssembly: true);
        Assert.True(result.ExitCode == 0, $"Consumer build should succeed (exit {result.ExitCode}).");
        Assert.DoesNotContain(UnresolvedSpinScript, result.Output);

        // Namespacing is on by default: both the plugin's and the consumer's own assets compile
        // under their rooted URLs.
        var dbDir = Path.Combine(consumerDir, "obj", "stride", "assetbuild", "data", "db");
        var index = File.ReadAllText(IndexFile(dbDir));
        Assert.Matches(@"(?m)^/StrideAssetPlugin/PluginPage ", index);
        Assert.Matches(@"(?m)^/Consumer/Page ", index);

        // The consumer's StrideAssetNamespaceUsing items bring both namespaces into scope: the
        // deployed alias table maps bare URLs to the rooted ones.
        var aliases = File.ReadAllText(Path.Combine(consumerDir, "bin", "Debug", "net10.0", "data", "db", "aliases"));
        Assert.Contains("PluginPage|/StrideAssetPlugin/PluginPage", aliases);
        Assert.Contains("Page|/Consumer/Page", aliases);

        // Stride.AssetCompiler is build-only: Consumer.Game's plain reference brings its build targets, and
        // neither the compiler nor a dependency only it has (Mono.Options) reaches the output folder.
        var binDir = Path.Combine(consumerDir, "bin", "Debug", "net10.0");
        Assert.False(File.Exists(Path.Combine(binDir, "Stride.AssetCompiler.dll")), "Stride.AssetCompiler.dll was copied to the consumer output.");
        Assert.False(File.Exists(Path.Combine(binDir, "Mono.Options.dll")), "Mono.Options.dll (an asset compiler dependency) was copied to the consumer output.");

        AssertRuntimeContentResolves(consumerDir);
    }

    /// <summary>The content index in the db dir (the glob also matches its .closure sibling).</summary>
    private static string IndexFile(string dbDir) =>
        Directory.GetFiles(dbDir, "index.Consumer.*").Single(f => !f.EndsWith(".closure"));

    /// <summary>Run the built consumer: it loads content by rooted and bare (aliased) URLs.</summary>
    private void AssertRuntimeContentResolves(string consumerDir)
    {
        var binDir = Path.Combine(consumerDir, "bin", "Debug", "net10.0");
        var run = Dotnet.Exec(["exec", Path.Combine(binDir, "Consumer.dll")], binDir, output, timeoutMin: 2);
        Assert.True(run.ExitCode == 0, $"Consumer runtime content check failed (exit {run.ExitCode}).");
        Assert.Contains("CONTENT OK PluginPage", run.Output);
    }

    [Fact]
    public void PluginPackedWithTargetFrameworksShipsItsAssets()
    {
        // A project with TargetFrameworks packs in its outer build, which NuGet gives the buildMultiTargeting/ files of
        // its packages only: the packed sdpkg and the plugin's page must still reach the consumer.
        var (result, consumerDir) = RunCase(declareAssetAssembly: true, targetFrameworks: true);
        Assert.True(result.ExitCode == 0, $"Consumer build should succeed (exit {result.ExitCode}).");
        Assert.DoesNotContain(UnresolvedSpinScript, result.Output);

        var dbDir = Path.Combine(consumerDir, "obj", "stride", "assetbuild", "data", "db");
        Assert.Matches(@"(?m)^/StrideAssetPlugin/PluginPage ", File.ReadAllText(IndexFile(dbDir)));
    }

    [Fact]
    public void PluginWithUpgradeStepsNotRunFailsItsPackWithTargetFrameworks()
    {
        // The upgrade record is below the Stride references: the pack check fails the pack, from an inner build
        var (pluginDir, version) = PluginWithTargetFrameworks("tfms-upgrade-check");
        var pluginProject = Path.Combine(pluginDir, "StrideAssetPlugin.csproj");
        File.WriteAllText(pluginProject, File.ReadAllText(pluginProject).Replace("</Project>", """
              <ItemGroup>
                <StrideUpgradeRecord Include="Stride" Version="4.5.0" />
              </ItemGroup>
            </Project>
            """));

        var pack = Dotnet.Exec(["pack", pluginProject, "-c", "Debug", "-nr:false", "-v:m", $"-p:StrideEngineVersion={version}", "-o", Path.Combine(pluginDir, "out")],
            pluginDir, output, timeoutMin: 10);
        Assert.True(pack.ExitCode != 0, "The pack of a project whose upgrade steps didn't run should fail.");
        Assert.Contains("error Stride-4.5.1-C1", pack.Output);
    }

    [Fact]
    public void StrideUpgradeAssetsRunsWithTargetFrameworks()
    {
        // A target named on the command line runs in the outer build, which forwards it to an inner build
        var (pluginDir, version) = PluginWithTargetFrameworks("tfms-upgrade-assets");
        // The asset compiler restores the project itself, without the properties of the command line
        var pluginProject = Path.Combine(pluginDir, "StrideAssetPlugin.csproj");
        File.WriteAllText(pluginProject, File.ReadAllText(pluginProject).Replace("$(StrideEngineVersion)", version));

        var result = Dotnet.Exec(["build", pluginProject, "-t:StrideUpgradeAssets", "-c", "Debug", "-nr:false", "-v:m"], pluginDir, output, timeoutMin: 10);
        Assert.True(result.ExitCode == 0, $"StrideUpgradeAssets should succeed (exit {result.ExitCode}).");
    }

    /// <summary>A copy of the plugin that sets TargetFrameworks, in a case tree of its own.</summary>
    private (string PluginDir, string Version) PluginWithTargetFrameworks(string name)
    {
        TestEnvironment.EnsureSharedPackages();
        var caseDir = Path.Combine(TestEnvironment.CasesRoot, $"plugin-{name}-{Guid.NewGuid():N}");
        caseDirs.Add(caseDir);
        var pluginDir = Path.Combine(caseDir, "plugin");
        TestEnvironment.CopyDirectory(Path.Combine(TestEnvironment.FixturesDir(), "Plugin"), pluginDir);
        NuGetConsumerFeed.WriteStrictNuGetConfig(pluginDir);
        UseTargetFrameworks(Path.Combine(pluginDir, "StrideAssetPlugin.csproj"));
        return (pluginDir, TestEnvironment.ResolveStrideVersion());
    }

    private static void UseTargetFrameworks(string project)
        => File.WriteAllText(project, File.ReadAllText(project).Replace("<TargetFramework>net10.0</TargetFramework>", "<TargetFrameworks>net10.0</TargetFrameworks>"));

    [Fact]
    public void ConsumerFailsWhenAssetAssemblyNotDeclared()
    {
        var (result, _) = RunCase(declareAssetAssembly: false);
        // Unresolved type is only a warning (IUnloadable substituted), so assert on the diagnostic
        // rather than the exit code.
        Assert.Contains(UnresolvedSpinScript, result.Output);
    }

    [Fact]
    public void PluginUrlsIdenticalViaProjectReference()
    {
        // PackageReference and ProjectReference are interchangeable: consuming the plugin as a
        // project must produce the same rooted URL and alias entry as consuming its nupkg.
        var (result, consumerDir) = RunCase(declareAssetAssembly: true, viaProjectReference: true);
        Assert.True(result.ExitCode == 0, $"Consumer build should succeed (exit {result.ExitCode}).");
        Assert.DoesNotContain(UnresolvedSpinScript, result.Output);

        var dbDir = Path.Combine(consumerDir, "obj", "stride", "assetbuild", "data", "db");
        var index = File.ReadAllText(IndexFile(dbDir));
        Assert.Matches(@"(?m)^/StrideAssetPlugin/PluginPage ", index);
        Assert.Matches(@"(?m)^/Consumer/Page ", index);

        var aliases = File.ReadAllText(Path.Combine(consumerDir, "bin", "Debug", "net10.0", "data", "db", "aliases"));
        Assert.Contains("PluginPage|/StrideAssetPlugin/PluginPage", aliases);

        AssertRuntimeContentResolves(consumerDir);
    }

    /// <summary>
    /// Pack the plugin into an isolated feed, then build the consumer against it. Each case runs in
    /// its own temp tree, with a packages folder of its own for the fixed 1.0.0 plugin package.
    /// </summary>
    private (ExecResult Result, string ConsumerDir) RunCase(bool declareAssetAssembly, bool viaProjectReference = false, bool targetFrameworks = false)
    {
        TestEnvironment.EnsureSharedPackages();
        var version = TestEnvironment.ResolveStrideVersion();
        var fixtures = TestEnvironment.FixturesDir();

        var caseDir = Path.Combine(TestEnvironment.CasesRoot,
            $"plugin-{(viaProjectReference ? "proj" : targetFrameworks ? "tfms" : declareAssetAssembly ? "pos" : "neg")}-{Guid.NewGuid():N}");
        caseDirs.Add(caseDir);
        var pluginDir = Path.Combine(caseDir, "plugin");
        var consumerDir = Path.Combine(caseDir, "consumer");
        var feedDir = Path.Combine(caseDir, "feed");
        TestEnvironment.CopyDirectory(Path.Combine(fixtures, "Plugin"), pluginDir);
        TestEnvironment.CopyDirectory(Path.Combine(fixtures, "Consumer"), consumerDir);
        Directory.CreateDirectory(feedDir);

        // Plugin restores Stride.* from bin/packages.
        NuGetConsumerFeed.WriteStrictNuGetConfig(pluginDir);
        if (targetFrameworks)
            UseTargetFrameworks(Path.Combine(pluginDir, "StrideAssetPlugin.csproj"));
        if (viaProjectReference)
        {
            // Same fixture consumed as a project instead of its nupkg.
            var gameProject = Path.Combine(consumerDir, "Consumer.Game", "Consumer.Game.csproj");
            File.WriteAllText(gameProject, File.ReadAllText(gameProject).Replace(
                """<PackageReference Include="StrideAssetPlugin" Version="1.0.0" />""",
                """<ProjectReference Include="..\..\plugin\StrideAssetPlugin.csproj" />"""));
        }
        else
        {
            var packArgs = new List<string>
            {
                "pack", Path.Combine(pluginDir, "StrideAssetPlugin.csproj"),
                "-c", "Debug", "-nr:false", "-v:m",
                $"-p:StrideEngineVersion={version}",
                "-o", feedDir,
            };
            if (!declareAssetAssembly)
                packArgs.Add("-p:StrideContainsAssetTypes=false");
            var pack = Dotnet.Exec(packArgs, pluginDir, output, timeoutMin: 10);
            Assert.True(pack.ExitCode == 0, $"Plugin pack failed with exit {pack.ExitCode}");
        }

        // Consumer restores Stride.* from bin/packages and StrideAssetPlugin from the fresh feed.
        NuGetConsumerFeed.WriteStrictNuGetConfig(consumerDir,
            [new ExtraFeed("plugin-feed", feedDir, "StrideAssetPlugin")]);
        return (ConsumerBuild.Run(Path.Combine(consumerDir, "Consumer.csproj"), consumerDir, output, timeoutMin: 10,
            $"-p:StrideEngineVersion={version}"), consumerDir);
    }
}
