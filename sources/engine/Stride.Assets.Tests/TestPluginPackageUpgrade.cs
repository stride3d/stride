// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Stride.Core.Assets;
using Stride.Core.Assets.Diagnostics;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// The 4.5 upgrade adds the plugin packages whose asset files a project has, since Stride.Assets no longer holds
    /// those asset types, and a build reports the asset files of a type no package registers.
    /// </summary>
    public class TestPluginPackageUpgrade : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-plugin-upgrade-{Guid.NewGuid():N}");

        public TestPluginPackageUpgrade()
        {
            Directory.CreateDirectory(Path.Combine(directory, "Assets", "Physics"));
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Fact]
        public void AddsThePackagesOfTheAssetFilesNotReferenced()
        {
            File.WriteAllText(Path.Combine(directory, "Assets", "Intro.sdvid"), "");
            File.WriteAllText(Path.Combine(directory, "Assets", "Physics", "Rock.sdhull"), "");
            File.WriteAllText(Path.Combine(directory, "Assets", "Physics", "Ground.sdphy"), "");
            File.WriteAllText(Path.Combine(directory, "Assets", "Physics", "Level.sdnavmesh"), "");

            var missing = StridePackageUpgrader.FindMissingPluginPackages([directory], ["Stride.Engine", "Stride.Physics"]);

            // A navigation mesh needs Stride.Navigation, its runtime type's package, even next to Stride.Physics
            Assert.Equal(new[] { "Stride.BepuPhysics", "Stride.Navigation", "Stride.Video" }, missing.Order());
        }

        [Fact]
        public void IgnoresBuildOutputAndOtherFiles()
        {
            Directory.CreateDirectory(Path.Combine(directory, "obj", "stride"));
            Directory.CreateDirectory(Path.Combine(directory, "bin"));
            File.WriteAllText(Path.Combine(directory, "obj", "stride", "Intro.sdvid"), "");
            File.WriteAllText(Path.Combine(directory, "bin", "Rock.sdhull"), "");
            File.WriteAllText(Path.Combine(directory, "Assets", "MainScene.sdscene"), "");

            Assert.Empty(StridePackageUpgrader.FindMissingPluginPackages([directory], ["Stride.Engine"]));
        }

        [Fact]
        public void FindsTheAssetsInTheAssetFoldersOfThePackage()
        {
            // The template layout: the .sdpkg next to the project reads its assets from ../Assets/Shared
            var path = WriteTemplateLayout();
            // Not in an asset folder, so not an asset
            File.WriteAllText(Path.Combine(directory, "MyGame.Game", "Intro.sdvid"), "!Video");
            var project = new Project(path, null, null, new Microsoft.Build.Evaluation.ProjectCollection());
            var solutionProject = Assert.IsType<SolutionProject>(Package.LoadProject(new LoggerResult(), path));
            var context = new ProjectUpgradeContext(project, solutionProject, new UFile(path), new LoggerResult());

            StridePackageUpgrader.AddPluginPackageReferences(context);

            Assert.True(context.IsDirty);
            var added = project.Xml.Items.Where(x => x.ItemType == "PackageReference").Select(x => x.Include);
            Assert.Equal(new[] { "Stride.Engine", "Stride.Audio" }, added);
        }

        [Fact]
        public void ReportsTheAssetFilesOfATypeNoPackageRegisters()
        {
            var path = WriteTemplateLayout();
            File.WriteAllText(Path.Combine(directory, "Assets", "Shared", "Thing.sdmyplugin"), "!MyPluginAsset,MyPlugin\nId: 1b4f1e3a-6a1b-4b6e-9f0d-2c3d4e5f6071\n");
            // No Yaml type tag: not an asset
            File.WriteAllText(Path.Combine(directory, "Assets", "Shared", "Notes.sdjunk"), "not yaml");
            var package = Package.LoadProject(new LoggerResult(), path).Package;
            var log = new LoggerResult();

            // As in a build of a project that doesn't reference Stride.Audio
            StridePackageUpgrader.ReportAssetFilesOfUnknownType(package, extension => extension != ".sdsnd" && AssetRegistry.IsAssetFileExtension(extension), log);

            var messages = log.Messages.Cast<AssetLogMessage>().OrderBy(x => x.File, StringComparer.Ordinal).ToList();
            Assert.Equal(2, messages.Count);
            var sound = messages[0];
            Assert.Equal(Path.Combine(directory, "Assets", "Shared", "Music.sdsnd"), sound.File);
            Assert.Equal(LogMessageType.Error, sound.Type);
            Assert.Equal(StridePackageUpgrader.PluginPackagesStepId, sound.Code);
            Assert.Contains("Stride.Audio", sound.Text, StringComparison.Ordinal);
            Assert.Contains("https://doc.stride3d.net/en/upgrade/4.5.html#stride-4.5.0-p2", sound.Text, StringComparison.Ordinal);
            var thing = messages[1];
            Assert.Equal(Path.Combine(directory, "Assets", "Shared", "Thing.sdmyplugin"), thing.File);
            Assert.Equal(LogMessageType.Warning, thing.Type);
            Assert.Equal(nameof(AssetMessageCode.AssetOfUnknownType), thing.Code);
            Assert.Contains(".sdmyplugin", thing.Text, StringComparison.Ordinal);
        }

        [Fact]
        public void ThePluginPackagesStepHasItsId()
        {
            var registry = new UpgradeRegistry();
            new StridePackageUpgrader().DeclareUpgrades(registry);

            var step = registry.GetSteps(StridePackageUpgrader.UpgraderName).Single(x => x.Title == "Add the plugin packages whose assets the project has");
            Assert.Equal(StridePackageUpgrader.PluginPackagesStepId, step.Id);
        }

        // MyGame.Game/MyGame.Game.csproj referencing Stride.Engine, its .sdpkg reading ../Assets/Shared, and a sound there
        private string WriteTemplateLayout()
        {
            Directory.CreateDirectory(Path.Combine(directory, "MyGame.Game"));
            Directory.CreateDirectory(Path.Combine(directory, "Assets", "Shared"));
            File.WriteAllText(Path.Combine(directory, "Assets", "Shared", "Music.sdsnd"), "!Sound\nId: 2c5e7a1b-3d4f-4a6b-8c9d-0e1f2a3b4c5d\n");
            File.WriteAllText(Path.Combine(directory, "MyGame.Game", "MyGame.Game.sdpkg"), """
                !Package
                SerializedVersion: {Assets: 3.1.0.0}
                Meta:
                    Name: MyGame.Game
                    Version: 1.0.0
                    Authors: []
                    Owners: []
                    Dependencies: null
                AssetFolders:
                    -   Path: !dir ../Assets/Shared
                    -   Path: !dir Effects
                ResourceFolders:
                    - !dir ../Resources

                """);
            var path = Path.Combine(directory, "MyGame.Game", "MyGame.Game.csproj");
            File.WriteAllText(path, """
                <Project>
                  <ItemGroup>
                    <PackageReference Include="Stride.Engine" Version="4.4.3" />
                  </ItemGroup>
                </Project>
                """);
            return path;
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void LeavesThePackagesToAddWhenStrideEngineComesFromAnImportedFile(bool videoImported, bool leftToAdd)
        {
            // As from a Directory.Build.props, where the user adds the packages by hand before a retry
            File.WriteAllText(Path.Combine(directory, "Assets", "Intro.sdvid"), "");
            var video = videoImported ? "<PackageReference Include=\"Stride.Video\" Version=\"4.5.0\" />" : "";
            File.WriteAllText(Path.Combine(directory, "Engine.props"), $"""
                <Project>
                  <ItemGroup>
                    <PackageReference Include="Stride.Engine" Version="4.5.0" />
                    {video}
                  </ItemGroup>
                </Project>
                """);
            var path = Path.Combine(directory, "Game.csproj");
            File.WriteAllText(path, """
                <Project>
                  <Import Project="Engine.props" />
                </Project>
                """);
            var project = new Project(path, null, null, new Microsoft.Build.Evaluation.ProjectCollection());
            var context = new ProjectUpgradeContext(project, null!, new UFile(path), new LoggerResult());

            StridePackageUpgrader.AddPluginPackageReferences(context);

            Assert.False(context.IsDirty);
            if (leftToAdd)
                Assert.Contains("Stride.Video", Assert.Single(context.FailedUnits).Error, StringComparison.Ordinal);
            else
                Assert.Empty(context.FailedUnits);
        }
    }
}
