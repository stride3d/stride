// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Stride.Assets.Templates;
using Stride.Core;
using Xunit;

namespace Stride.Packaging.Tests;

/// <summary>
/// A template package made as a third party makes one: a project outside the repository that references the packed
/// Stride.Templates.Build, with a game whose sample uses a plugin of the same author, and an asset pack. The package
/// packs, the game made from it builds, and the CLI and Game Studio accept it.
/// </summary>
public sealed class TemplateAuthoringTests : IDisposable
{
    private readonly ITestOutputHelper output;
    private readonly List<string> caseDirs = [];
    public TemplateAuthoringTests(ITestOutputHelper output) => this.output = output;

    // xUnit creates an instance per test: its case trees go once the test is done with them
    public void Dispose()
    {
        foreach (var caseDir in caseDirs)
            TestEnvironment.DeleteCaseDirectory(caseDir, output);
    }

    [Fact]
    public void AThirdPartyTemplatePackagePacksAndItsGameBuilds()
    {
        var (templatesDir, feedDir, version) = Case("pack");

        // The plugin's package, which the game made from the template restores
        var packPlugin = Dotnet.Exec(["pack", Path.Combine(templatesDir, "..", "Plugin", "StrideAssetPlugin.csproj"), "-c", "Debug", "-nr:false", "-v:m", $"-p:StrideEngineVersion={version}", "-o", feedDir],
            templatesDir, output, timeoutMin: 10);
        Assert.True(packPlugin.ExitCode == 0, $"Plugin pack failed with exit {packPlugin.ExitCode}");

        var outDir = Path.Combine(templatesDir, "out");
        var pack = Pack(templatesDir, version, outDir, "-p:StrideVerifyTemplates=true");
        Assert.True(pack.ExitCode == 0, $"Template package pack failed with exit {pack.ExitCode}");

        var nupkg = Assert.Single(Directory.GetFiles(outDir, "Acme.Templates.*.nupkg"));
        using (var package = ZipFile.OpenRead(nupkg))
        {
            var metadata = Metadata(package);
            Assert.Contains(metadata.Descendants(), e => e.Name.LocalName == "packageType" && (string?)e.Attribute("name") == "Template");
            Assert.Contains("stride-template", metadata.Elements().Single(e => e.Name.LocalName == "tags").Value.Split(' '));
            var dependencies = metadata.Descendants().Where(e => e.Name.LocalName == "dependency").ToList();
            var marker = Assert.Single(dependencies);
            Assert.Equal("Stride.Core", (string?)marker.Attribute("id"));
            Assert.Equal(version, (string?)marker.Attribute("version"));

            var entries = package.Entries.Select(e => e.FullName).ToList();
            Assert.DoesNotContain(entries, e => e.StartsWith("content/acme-demo/MyTemplate.Tests/", StringComparison.Ordinal));
            foreach (var platform in new[] { "Windows", "Linux", "macOS", "iOS", "Android" })
                Assert.Contains($"content/acme-demo/MyTemplate.{platform}/MyTemplate.{platform}.csproj", entries);
            var game = XDocument.Load(package.GetEntry("content/acme-demo/MyTemplate.Game/MyTemplate.Game.csproj")!.Open());
            Assert.DoesNotContain(game.Descendants(), e => e.Name.LocalName == "ProjectReference");
            Assert.Equal(version, PackageReferenceVersion(game, "Stride.Engine"));
            Assert.Equal("1.0.0", PackageReferenceVersion(game, "StrideAssetPlugin"));

            Assert.Contains(entries, e => e.StartsWith("content/acme-pack-rocks/Assets/", StringComparison.Ordinal));
            using (var reader = new StreamReader(package.GetEntry("content/acme-pack-rocks/.template.config/template.json")!.Open()))
                Assert.Contains("\"type\": \"item\"", reader.ReadToEnd());
            using (var reader = new StreamReader(package.GetEntry("content/templates.sdtpls")!.Open()))
                Assert.Equal(2, reader.ReadToEnd().Split("\n---").Length);
        }

        // The verify step made a game from acme-demo and built its library, then the project of this machine's
        // platform, which compiles the assets
        var host = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
        Assert.Contains($"Template 'acme-demo': built TemplateCheck.Game, TemplateCheck.{host}", pack.Output);

        // What stride template add and Game Studio's Template packages window check first
        var installer = new TemplatePackageInstaller(new NoStore(), new PackageVersion(version), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var info = installer.InspectFile(nupkg);
        Assert.Equal(1, info.GameTemplates);
        Assert.Equal(1, info.AssetPacks);
        Assert.Null(installer.Refusal(info));
    }

    [Fact]
    public void AMarkerAtAnotherVersionStopsThePack()
    {
        var (templatesDir, _, version) = Case("marker");
        var project = Path.Combine(templatesDir, "Acme.Templates", "Acme.Templates.csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace(
            """<PackageReference Include="Stride.Core" Version="$(StrideEngineVersion)" """,
            """<PackageReference Include="Stride.Core" Version="0.0.1-alpha" """));

        var outDir = Path.Combine(templatesDir, "out");
        var pack = Pack(templatesDir, version, outDir);

        Assert.NotEqual(0, pack.ExitCode);
        Assert.Contains("'0.0.1-alpha'", pack.Output);
        Assert.Contains($"'{version}'", pack.Output);
        Assert.False(Directory.Exists(outDir) && Directory.EnumerateFiles(outDir, "*.nupkg").Any());
    }

    /// <summary>
    /// A case tree with the plugin fixture and the template package fixture side by side, as in the fixtures folder, and a
    /// feed for the plugin's package.
    /// </summary>
    private (string TemplatesDir, string FeedDir, string Version) Case(string name)
    {
        TestEnvironment.EnsureSharedPackages();
        var version = TestEnvironment.ResolveStrideVersion();
        var caseDir = Path.Combine(TestEnvironment.CasesRoot, $"templates-{name}-{Guid.NewGuid():N}");
        caseDirs.Add(caseDir);
        var templatesDir = Path.Combine(caseDir, "TemplatePackage");
        var feedDir = Path.Combine(caseDir, "feed");
        TestEnvironment.CopyDirectory(Path.Combine(TestEnvironment.FixturesDir(), "Plugin"), Path.Combine(caseDir, "Plugin"));
        TestEnvironment.CopyDirectory(Path.Combine(TestEnvironment.FixturesDir(), "TemplatePackage"), templatesDir);
        Directory.CreateDirectory(feedDir);
        // Stride.* (Stride.Templates.Build among them) from bin/packages, the plugin from its feed; the plugin's project
        // and the work folders of the verify step are under this folder too
        NuGetConsumerFeed.WriteStrictNuGetConfig(caseDir, [new ExtraFeed("plugin-feed", feedDir, "StrideAssetPlugin")]);
        return (templatesDir, feedDir, version);
    }

    private ExecResult Pack(string templatesDir, string version, string outDir, params string[] extraArgs)
        => Dotnet.Exec(["pack", Path.Combine(templatesDir, "Acme.Templates", "Acme.Templates.csproj"), "-c", "Debug", "-nr:false", "-v:m", $"-p:StrideEngineVersion={version}", "-o", outDir, .. extraArgs],
            templatesDir, output, timeoutMin: 20);

    private static string? PackageReferenceVersion(XDocument project, string packageId)
        => (string?)project.Descendants().Single(e => e.Name.LocalName == "PackageReference" && (string?)e.Attribute("Include") == packageId).Attribute("Version");

    private static XElement Metadata(ZipArchive package)
    {
        var nuspec = package.Entries.Single(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.Ordinal));
        using var stream = nuspec.Open();
        return XDocument.Load(stream).Root!.Elements().Single(e => e.Name.LocalName == "metadata");
    }

    /// <summary>The installer reads a file only: no store behind it.</summary>
    private sealed class NoStore : ITemplatePackageStore
    {
        public IReadOnlyList<TemplatePackageCandidate> GetInstalled() => throw new NotSupportedException();
        public Task<IReadOnlyList<TemplatePackageInfo>> FindInSourcesAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DownloadAsync(string id, PackageVersion version, string source, string destinationFile, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AddFileAsync(string id, PackageVersion version, string nupkgPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task UninstallAsync(IReadOnlyList<TemplatePackageCandidate> installed, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
