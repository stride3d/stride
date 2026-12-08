// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Text;
using Xunit;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// Tests the 3.1.0.2 (particle) and 3.1.0.3 (UI) upgrades of the plugin render features in derived compositors, and the
    /// 3.1.0.4 upgrade of a forward renderer's VR settings to its VR provider.
    /// </summary>
    public class TestGraphicsCompositorUpgrader
    {
        private const string ParticleFeature = "9013eab3ea0ef6c98bf133b86c173d45";
        private const string UIFeature = "93933ad00d0c357d4915ad462cbfd04c";
        private const string MeshFeature = "5eeae53de8f0e5f60ea7d76afd46b39f";
        private const string Level10 = "823a81bf-bac0-4552-9267-aeed499c40df:DefaultGraphicsCompositorLevel10";
        private const string Level9 = "9af53371-51ba-49fc-b420-ee7874892e75:/Stride.Engine/DefaultGraphicsCompositorLevel9";

        [Fact]
        public void DerivedCompositorOwnsItsUIFeature()
        {
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature + "*", version: "3.1.0.2"));

            AssertContains($"{UIFeature}*: !Stride.Rendering.UI.UIRenderFeature,Stride.UI", upgraded);
            AssertContains($"{MeshFeature}: !Stride.Rendering.MeshRenderFeature,Stride.Rendering", upgraded);
            AssertContains("SerializedVersion: {Stride: 3.1.0.4}", upgraded);
        }

        [Fact]
        public void OlderDerivedCompositorOwnsBothPluginFeatures()
        {
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature));

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
            AssertContains($"{UIFeature}*: !Stride.Rendering.UI", upgraded);
        }

        [Theory]
        [InlineData(Level10)]
        [InlineData(Level9)]
        [InlineData("472e6944-3ddc-47db-8d6f-2e0a987475ec:/Stride.Voxels/DefaultGraphicsCompositorVoxels")]
        public void DerivedCompositorOwnsItsParticleFeature(string archetype)
        {
            var upgraded = Upgrade(Compositor(archetype, particleKey: ParticleFeature));

            AssertContains($"{ParticleFeature}*: !Stride.Particles.Rendering.ParticleEmitterRenderFeature,Stride.Particles", upgraded);
            AssertContains($"{MeshFeature}: !Stride.Rendering.MeshRenderFeature,Stride.Rendering", upgraded);
            AssertContains("SerializedVersion: {Stride: 3.1.0.4}", upgraded);
        }

        [Fact]
        public void OwnedParticleFeatureIsLeftAlone()
        {
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature + "*"));

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
            AssertDoesNotContain($"{ParticleFeature}**", upgraded);
        }

        [Fact]
        public void SealedParticleFeatureIsOwnedAndStaysSealed()
        {
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature + "!"));

            AssertContains($"{ParticleFeature}*!: !Stride.Particles", upgraded);
        }

        [Fact]
        public void CompositorWithoutArchetypeIsLeftAlone()
        {
            var upgraded = Upgrade(Compositor(archetype: null, particleKey: ParticleFeature));

            AssertContains($"{ParticleFeature}: !Stride.Particles", upgraded);
            AssertContains("SerializedVersion: {Stride: 3.1.0.4}", upgraded);
        }

        [Fact]
        public void ProjectWithThePluginsOwnsTheirFeatures()
        {
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: ["Stride.Engine", "Stride.Particles", "Stride.UI"]);

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
            AssertContains($"{UIFeature}*: !Stride.Rendering.UI", upgraded);
        }

        [Fact]
        public void ProjectWithoutAPluginDropsItsFeature()
        {
            var logger = new LoggerResult();
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: ["Stride.Engine", "Stride.UI"], logger: logger);

            AssertDoesNotContain("ParticleEmitterRenderFeature", upgraded);
            AssertContains($"{UIFeature}*: !Stride.Rendering.UI", upgraded);
            AssertContains($"{MeshFeature}: !Stride.Rendering.MeshRenderFeature,Stride.Rendering", upgraded);
            AssertContains("SerializedVersion: {Stride: 3.1.0.4}", upgraded);
            // Never silently
            Assert.Contains(logger.Messages, m => m.Type == LogMessageType.Warning && m.Text.Contains("removed", StringComparison.Ordinal));
        }

        [Fact]
        public void ProjectWithRestoreErrorsKeepsTheFeatures()
        {
            // The plugins may be what failed to restore: their features are kept, with a warning
            var logger = new LoggerResult();
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: ["Stride.Engine"], restoreErrors: true, logger: logger);

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
            AssertContains($"{UIFeature}*: !Stride.Rendering.UI", upgraded);
            Assert.Contains(logger.Messages, m => m.Type == LogMessageType.Warning && m.Text.Contains("kept", StringComparison.Ordinal));
        }

        [Fact]
        public void ProjectDeclaringAPluginKeepsItsFeature()
        {
            // Declared but not resolved: the feature is kept
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: ["Stride.Engine", "Stride.UI"], declared: ["Stride.Particles"]);

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
        }

        [Fact]
        public void ProjectWithUnresolvedDependenciesKeepsTheFeatures()
        {
            // A failed restore leaves the dependencies empty
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: []);

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
            AssertContains($"{UIFeature}*: !Stride.Rendering.UI", upgraded);
        }

        [Fact]
        public void DependencyPackageKeepsTheFeatures()
        {
            // A package the game uses (from NuGet) keeps the item
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: ["Stride.Engine"], packageName: "SomeLibrary", dependencyPackage: true);

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
        }

        [Fact]
        public void PluginPackageKeepsItsOwnFeature()
        {
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: ["Stride.Engine"], packageName: "Stride.Particles");

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
        }

        [Fact]
        public void DependencyNamesIgnoreCase()
        {
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: ["stride.engine", "stride.particles"]);

            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
        }

        [Fact]
        public void ProjectWithoutUIDropsTheUIFeature()
        {
            var upgraded = Upgrade(Compositor(Level10, particleKey: ParticleFeature), dependencies: ["Stride.Engine", "Stride.Particles"]);

            AssertDoesNotContain("UIRenderFeature", upgraded);
            AssertContains($"{ParticleFeature}*: !Stride.Particles", upgraded);
        }

        [Fact]
        public void CompositorDerivedFromAnotherCompositorFollowsItsBase()
        {
            // The base, derived from an engine default, owns the item after its own upgrade
            var upgraded = Upgrade(Compositor("c73fddfe-01b7-4fe0-ab60-51f001463388:GraphicsCompositor", particleKey: ParticleFeature));

            AssertContains($"{ParticleFeature}: !Stride.Particles", upgraded);
            AssertContains("SerializedVersion: {Stride: 3.1.0.4}", upgraded);
        }

        private const string HeadsetProvider = "!Stride.VirtualReality.VRHeadsetProvider,Stride.VirtualReality";

        [Fact]
        public void DisabledVRSettingsGo()
        {
            var upgraded = Upgrade(VRCompositor(Level10, """
                            Enabled: false
                            RequiredApis: {}
                            Overlays: {}
                """));

            AssertDoesNotContain("VRSettings", upgraded);
            AssertDoesNotContain("VirtualReality", upgraded);
            AssertContains("MSAALevel: None", upgraded);
        }

        [Fact]
        public void EnabledVRSettingsBecomeAHeadsetProviderOwnedByADerivedCompositor()
        {
            var logger = new LoggerResult();
            var upgraded = Upgrade(VRCompositor(Level10, """
                            Enabled*: true
                            IgnoreCameraRotation*: false
                            RequiredApis:
                                e54e77659c7d764b872af6789f118f45*:
                                    Api: Oculus
                                    ResolutionScale: 1.0
                                0ab34c4183f45b0246cd106c551cd65b*:
                                    Api: OpenVR
                                    ResolutionScale: 1.2
                            Overlays: {}
                """), logger: logger);

            // Owned by the derived compositor, and nothing inside it overrides the base, which has no provider
            AssertContains($"VirtualReality*: {HeadsetProvider}", upgraded);
            AssertContains("Enabled: true", upgraded);
            AssertContains("IgnoreCameraRotation: false", upgraded);
            AssertContains("e54e77659c7d764b872af6789f118f45:", upgraded);
            AssertContains("0ab34c4183f45b0246cd106c551cd65b:", upgraded);
            AssertDoesNotContain("Enabled*", upgraded);
            AssertDoesNotContain("e54e77659c7d764b872af6789f118f45*", upgraded);
            // Oculus became OpenXR, in its place before OpenVR
            Assert.True(upgraded.IndexOf("Api: OpenXR", StringComparison.Ordinal) is > 0 and var openXR && openXR < upgraded.IndexOf("Api: OpenVR", StringComparison.Ordinal), upgraded);
            AssertDoesNotContain("Oculus", upgraded);
            AssertDoesNotContain("VRSettings", upgraded);
            Assert.Contains(logger.Messages, m => m.Type == LogMessageType.Warning && m.Text.Contains("Oculus", StringComparison.Ordinal));
        }

        [Fact]
        public void OculusAndWindowsMixedRealityGoWhenOpenXRIsListed()
        {
            var upgraded = Upgrade(VRCompositor(archetype: null, """
                            Enabled: true
                            RequiredApis:
                                aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa:
                                    Api: Oculus
                                    ResolutionScale: 1.0
                                bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb:
                                    Api: WindowsMixedReality
                                    ResolutionScale: 1.0
                                cccccccccccccccccccccccccccccccc:
                                    Api: OpenXR
                                    ResolutionScale: 1.0
                            Overlays: {}
                """));

            AssertContains($"VirtualReality: {HeadsetProvider}", upgraded);
            AssertDoesNotContain("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", upgraded);
            AssertDoesNotContain("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", upgraded);
            AssertContains("Api: OpenXR", upgraded);
        }

        [Fact]
        public void DisabledVRSettingsWithAnApiStay()
        {
            // Turned off, but configured: the provider keeps the configuration
            var upgraded = Upgrade(VRCompositor(archetype: null, """
                            Enabled: false
                            RequiredApis:
                                aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa:
                                    Api: OpenVR
                                    ResolutionScale: 1.0
                            Overlays: {}
                """));

            AssertContains($"VirtualReality: {HeadsetProvider}", upgraded);
            AssertContains("Enabled: false", upgraded);
        }

        [Fact]
        public void VRSettingsWithOnlyWindowsMixedRealityGo()
        {
            var upgraded = Upgrade(VRCompositor(archetype: null, """
                            Enabled: false
                            RequiredApis:
                                aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa:
                                    Api: WindowsMixedReality
                                    ResolutionScale: 1.0
                            Overlays: {}
                """));

            AssertDoesNotContain("VirtualReality", upgraded);
            AssertDoesNotContain("VRSettings", upgraded);
        }

        private static void AssertContains(string expected, string text)
            => Assert.True(text.ReplaceLineEndings().Contains(expected.ReplaceLineEndings(), StringComparison.Ordinal), $"Expected to find:{Environment.NewLine}{expected}{Environment.NewLine}in:{Environment.NewLine}{text}");

        private static void AssertDoesNotContain(string unexpected, string text)
            => Assert.False(text.Contains(unexpected, StringComparison.Ordinal), $"Did not expect to find:{Environment.NewLine}{unexpected}{Environment.NewLine}in:{Environment.NewLine}{text}");

        private static string Compositor(string archetype, string particleKey, string version = "3.1.0.1")
        {
            var builder = new StringBuilder();
            builder.AppendLine("!GraphicsCompositorAsset");
            builder.AppendLine("Id: b346de3e-0e4b-4ee8-ab7a-5d75b37fe309");
            builder.AppendLine($"SerializedVersion: {{Stride: {version}}}");
            builder.AppendLine("Tags: []");
            if (archetype is not null)
                builder.AppendLine($"Archetype: {archetype}");
            builder.AppendLine("RenderFeatures:");
            builder.AppendLine($"    {MeshFeature}: !Stride.Rendering.MeshRenderFeature,Stride.Rendering");
            builder.AppendLine("        RenderStageSelectors: {}");
            builder.AppendLine($"    {particleKey}: !Stride.Particles.Rendering.ParticleEmitterRenderFeature,Stride.Particles");
            builder.AppendLine("        RenderStageSelectors: {}");
            builder.AppendLine($"    {UIFeature}: !Stride.Rendering.UI.UIRenderFeature,Stride.UI");
            builder.AppendLine("        RenderStageSelectors: {}");
            return builder.ToString();
        }

        // A shared forward renderer with the given VR settings (indented as members of the settings)
        private static string VRCompositor(string archetype, string settings)
        {
            var builder = new StringBuilder();
            builder.AppendLine("!GraphicsCompositorAsset");
            builder.AppendLine("Id: b346de3e-0e4b-4ee8-ab7a-5d75b37fe309");
            builder.AppendLine("SerializedVersion: {Stride: 3.1.0.3}");
            builder.AppendLine("Tags: []");
            if (archetype is not null)
                builder.AppendLine($"Archetype: {archetype}");
            builder.AppendLine("SharedRenderers:");
            builder.AppendLine("    60459475d3a3adaf2d1ba5d99913ca75: !Stride.Rendering.Compositing.ForwardRenderer,Stride.Engine");
            builder.AppendLine("        Id: 9a1a1b48-3cd9-4a5a-8bd1-a7d6ce2a8f6e");
            builder.AppendLine("        VRSettings:");
            builder.Append(settings.EndsWith('\n') ? settings : settings + Environment.NewLine);
            builder.AppendLine("        MSAALevel: None");
            return builder.ToString();
        }

        // Without dependencies, the asset is read outside a package
        private static string Upgrade(string yaml, string[] dependencies = null, string packageName = "MyGame.Game", bool dependencyPackage = false,
            bool restoreErrors = false, string[] declared = null, LoggerResult logger = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), "StrideTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "GraphicsCompositor.sdgfxcomp");
                File.WriteAllText(path, yaml);

                Package package = null;
                if (dependencies != null)
                {
                    package = new Package { Meta = { Name = packageName } };
                    // A project declaring dependencies is the asset compiler's (a solution project writes them to its project file)
                    PackageContainer container = dependencyPackage || declared != null
                        ? new StandalonePackage(package) { IsDependencyPackage = dependencyPackage }
                        : new SolutionProject(package, Guid.NewGuid(), Path.Combine(directory, $"{packageName}.csproj"));
                    foreach (var dependency in dependencies)
                        container.FlattenedDependencies.Add(new Dependency(dependency, new PackageVersion("4.5.0"), DependencyType.Package));
                    foreach (var dependency in declared ?? [])
                        container.DirectDependencies.Add(new DependencyRange(dependency, null, DependencyType.Package));
                    if (container is SolutionProject project)
                        project.HasRestoreErrors = restoreErrors;
                }

                logger ??= new LoggerResult();
                var file = new PackageLoadingAssetFile(path, directory);
                var context = new AssetMigrationContext(package, file.ToReference(), file.FilePath.ToOSPath(), logger);
                Assert.True(AssetMigration.MigrateAssetIfNeeded(context, file, "Stride"), "The compositor should need the upgrade.");
                Assert.False(logger.HasErrors, logger.ToText());
                return Encoding.UTF8.GetString(file.AssetContent);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }
    }
}
