// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using System.Xml.Linq;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Xunit;

namespace Stride.Assets.Tests
{
    public class TestDotNetNewTemplateGenerator
    {
        [Theory]
        [InlineData("""<PackageReference Include="Stride.Engine" Version="4.4.0" />""", "4.4.0")]
        [InlineData("""<PackageReference Include="Stride.Engine" PrivateAssets="contentfiles;analyzers" Version="4.4.0" />""", "4.4.0")]
        [InlineData("""<PackageReference Include="Stride.Engine"><Version>4.4.0-beta7</Version></PackageReference>""", "4.4.0-beta7")]
        [InlineData("""<PackageReference Include="Stride.Graphics" Version="4.4.0" />""", null)]
        public void ContentEngineVersion(string reference, string? expected)
        {
            var directory = Directory.CreateTempSubdirectory("stride-template-tests").FullName;
            try
            {
                var project = Path.Combine(directory, "Game.csproj");
                File.WriteAllText(project, $"""<Project><ItemGroup>{reference}</ItemGroup></Project>""");

                Assert.Equal(expected is null ? null : new PackageVersion(expected), DotNetNewTemplateGenerator.GetContentEngineVersion([project]));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void GeneratedProjectsRecordTheCurrentVersion()
        {
            var (game, windows) = Generate(StridePackageUpgrader.CurrentVersion);
            try
            {
                Assert.False(DotNetNewTemplateGenerator.IsOlderContent(Path.GetDirectoryName(Path.GetDirectoryName(game))!));
                Assert.Equal(StridePackageUpgrader.CurrentVersion, ReadRecord(game));
                Assert.Equal(StridePackageUpgrader.CurrentVersion, ReadRecord(windows));
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(game))!, recursive: true);
            }
        }

        [Fact]
        public void OlderContentKeepsItsVersionForTheUpgrade()
        {
            var (game, windows) = Generate("4.4.0");
            try
            {
                Assert.True(DotNetNewTemplateGenerator.IsOlderContent(Path.GetDirectoryName(Path.GetDirectoryName(game))!));
                Assert.Equal("4.4.0", XDocument.Load(game).Descendants("PackageReference").Single().Attribute("Version")?.Value);
                Assert.Equal("4.4.0", ReadRecord(game));
                Assert.Null(ReadRecord(windows));
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(game))!, recursive: true);
            }
        }

        [Fact]
        public async Task ARequiredPackageIsReferencedByTheNewGame()
        {
            var root = Directory.CreateTempSubdirectory("stride-template-tests").FullName;
            try
            {
                using var registry = new DotNetNewTemplateRegistry("4.5.6", Path.Combine(root, "profile"));
                var package = TemplatePackageFolder.Write(Path.Combine(root, "packages"), "Acme.Templates", "1.0.0",
                    new("acme-tiles", "Acme.Tiles", Item: true, Requires: "Acme.Plugin/0.1.0"),
                    new("acme-rocks", "Acme.Rocks", Item: true, Requires: "acme.plugin/0.1.0;Acme.Rocks.Runtime/2.0.0"),
                    new("acme-sky", "Acme.Sky", Item: true));
                Assert.True((await registry.InstallPackageAsync(package)).Success);

                var (project, log) = GenerateGame(registry, root, "WithPacks", "Acme.Tiles", "Acme.Rocks", "Acme.Sky");

                Assert.Equal([$"Stride.Engine {StridePackageUpgrader.CurrentVersion}", "Acme.Plugin 0.1.0", "Acme.Rocks.Runtime 2.0.0"], PackageReferences(project));
                foreach (var pack in new[] { "acme-tiles", "acme-rocks", "acme-sky" })
                    Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "Assets", $"{pack}.sdmat")), log.ToText());
                Assert.Contains(log.Messages, x => x.Type == LogMessageType.Info && x.Text.Contains("Acme.Plugin 0.1.0", StringComparison.Ordinal));
                Assert.False(log.HasErrors, log.ToText());

                (project, _) = GenerateGame(registry, root, "WithoutThePack", "Acme.Sky");
                Assert.Equal([$"Stride.Engine {StridePackageUpgrader.CurrentVersion}"], PackageReferences(project));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Theory]
        [InlineData("0.9.0", "0.10.0")]
        [InlineData("0.10.0", "0.9.0")]
        public async Task OfTheVersionsThatThePacksRequireTheHighestIsReferenced(string tilesVersion, string rocksVersion)
        {
            var root = Directory.CreateTempSubdirectory("stride-template-tests").FullName;
            try
            {
                using var registry = new DotNetNewTemplateRegistry("4.5.6", Path.Combine(root, "profile"));
                var package = TemplatePackageFolder.Write(Path.Combine(root, "packages"), "Acme.Templates", "1.0.0",
                    new("acme-tiles", "Acme.Tiles", Item: true, Requires: $"Acme.Plugin/{tilesVersion}"),
                    new("acme-rocks", "Acme.Rocks", Item: true, Requires: $"acme.plugin/{rocksVersion}"));
                Assert.True((await registry.InstallPackageAsync(package)).Success);

                var (project, log) = GenerateGame(registry, root, "Game", "Acme.Tiles", "Acme.Rocks");

                Assert.False(log.HasErrors, log.ToText());
                Assert.Equal([$"Stride.Engine {StridePackageUpgrader.CurrentVersion}", "Acme.Plugin 0.10.0"], PackageReferences(project), StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public async Task APackWithAnOddVersionIsNotPlaced()
        {
            var root = Directory.CreateTempSubdirectory("stride-template-tests").FullName;
            try
            {
                using var registry = new DotNetNewTemplateRegistry("4.5.6", Path.Combine(root, "profile"));
                var package = TemplatePackageFolder.Write(Path.Combine(root, "packages"), "Acme.Templates", "1.0.0",
                    new("acme-tiles", "Acme.Tiles", Item: true, Requires: "Acme.Plugin/latest"),
                    new("acme-rocks", "Acme.Rocks", Item: true, Requires: "Acme.Rocks.Runtime/2.0.0"));
                Assert.True((await registry.InstallPackageAsync(package)).Success);

                var (project, log) = GenerateGame(registry, root, "Game", "Acme.Tiles", "Acme.Rocks");

                var error = Assert.Single(log.Messages, x => x.Type == LogMessageType.Error);
                Assert.Contains("Acme.Plugin latest, which is not a version", error.Text);
                var assets = Path.Combine(Path.GetDirectoryName(project)!, "Assets");
                Assert.False(File.Exists(Path.Combine(assets, "acme-tiles.sdmat")), "The pack is placed.");
                Assert.True(File.Exists(Path.Combine(assets, "acme-rocks.sdmat")), log.ToText());
                Assert.Equal([$"Stride.Engine {StridePackageUpgrader.CurrentVersion}", "Acme.Rocks.Runtime 2.0.0"], PackageReferences(project));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public async Task APackThatIsNotPlacedAddsNoReference()
        {
            var root = Directory.CreateTempSubdirectory("stride-template-tests").FullName;
            try
            {
                using var registry = new DotNetNewTemplateRegistry("4.5.6", Path.Combine(root, "profile"));
                var package = TemplatePackageFolder.Write(Path.Combine(root, "packages"), "Acme.Templates", "1.0.0",
                    new TemplatePackageFolder.Template("acme-tiles", "Acme.Tiles", Item: true, Requires: "Acme.Plugin/0.1.0"));
                // A folder that no package folder receives
                Directory.CreateDirectory(Path.Combine(package, "content", "acme-tiles", "Other"));
                File.WriteAllText(Path.Combine(package, "content", "acme-tiles", "Other", "file.txt"), "content");
                Assert.True((await registry.InstallPackageAsync(package)).Success);

                var (project, log) = GenerateGame(registry, root, "Game", "Acme.Tiles");

                Assert.True(log.HasErrors);
                Assert.Equal([$"Stride.Engine {StridePackageUpgrader.CurrentVersion}"], PackageReferences(project));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private static (string Project, LoggerResult Log) GenerateGame(DotNetNewTemplateRegistry registry, string root, string name, params string[] packs)
        {
            var log = new LoggerResult();
            var parameters = new SessionTemplateGeneratorParameters { Name = name, OutputDirectory = new UDirectory(Path.Combine(root, name)), Logger = log };
            DotNetNewTemplateGenerator.SetAssetPacks(parameters, packs);
            Assert.True(new GameGenerator(registry).GenerateFilesOnly(parameters), log.ToText());
            return (Path.Combine(root, name, name, $"{name}.csproj"), log);
        }

        private static IEnumerable<string> PackageReferences(string project)
            => XDocument.Load(project).Descendants("PackageReference").Select(x => $"{(string?)x.Attribute("Include")} {(string?)x.Attribute("Version")}");

        // Generates a game library written for Stride contentVersion, with its record, and a platform project that references it
        private static (string Game, string Windows) Generate(string contentVersion)
        {
            var directory = Directory.CreateTempSubdirectory("stride-template-tests").FullName;
            var game = Path.Combine(directory, "Game", "Game.csproj");
            var windows = Path.Combine(directory, "Game.Windows", "Game.Windows.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(game)!);
            Directory.CreateDirectory(Path.GetDirectoryName(windows)!);
            File.WriteAllText(game, $"""
                <Project>
                  <ItemGroup>
                    <PackageReference Include="Stride.Engine" Version="{contentVersion}" />
                    <StrideUpgradeRecord Include="Stride" Version="{contentVersion}" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(windows, """<Project><ItemGroup><ProjectReference Include="..\Game\Game.csproj" /></ItemGroup></Project>""");

            var parameters = new SessionTemplateGeneratorParameters { OutputDirectory = new UDirectory(directory), Logger = new LoggerResult() };
            Assert.True(new Generator().Upgrade(parameters));
            return (game, windows);
        }

        private static string? ReadRecord(string project)
        {
            var record = XDocument.Load(project).Descendants(PackageUpgrader.UpgradeRecordItem).SingleOrDefault();
            if (record is not null)
                Assert.Equal(StridePackageUpgrader.UpgraderName, (string?)record.Attribute("Include"));
            return (string?)record?.Attribute("Version");
        }

        private sealed class Generator : DotNetNewTemplateGenerator
        {
            public bool Upgrade(SessionTemplateGeneratorParameters parameters) => UpgradeGeneratedProjects(parameters);
        }

        // Writes the game library itself, and takes the packs from a registry of the test
        private sealed class GameGenerator(DotNetNewTemplateRegistry registry) : DotNetNewTemplateGenerator
        {
            protected override DotNetNewTemplateRegistry Registry => registry;

            protected override string InstantiateFiles(SessionTemplateGeneratorParameters parameters, bool skipSolution = false)
            {
                var project = Path.Combine(parameters.OutputDirectory.ToOSPath(), parameters.Name, $"{parameters.Name}.csproj");
                Directory.CreateDirectory(Path.GetDirectoryName(project)!);
                File.WriteAllText(project, $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <ItemGroup>
                        <PackageReference Include="Stride.Engine" Version="{StridePackageUpgrader.CurrentVersion}" />
                      </ItemGroup>
                    </Project>
                    """);
                var sdpkg = Path.ChangeExtension(project, ".sdpkg");
                File.WriteAllText(sdpkg, """
                    !Package
                    SerializedVersion: {Assets: 3.1.0.0}
                    AssetFolders:
                        -   Path: !dir Assets
                    """);
                return sdpkg;
            }
        }
    }
}
