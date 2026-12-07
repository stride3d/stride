// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// The 4.5.10 project upgrade: Stride.Engine no longer brings Stride.VirtualReality, so a project that uses VR gets a
    /// Stride.VirtualReality reference shaped like its Stride.Engine one.
    /// </summary>
    public class TestVirtualRealityProjectUpgrade : IDisposable
    {
        private const string EngineReference = """
            <Project>
              <ItemGroup>
                <PackageReference Include="Stride.Engine" Version="4.5.0" PrivateAssets="none" />
                <Compile Include="Player.cs" />
              </ItemGroup>
            </Project>
            """;

        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-vr-upgrade-{Guid.NewGuid():N}");

        public TestVirtualRealityProjectUpgrade()
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Player.cs"), "class Player { }");
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Theory]
        [InlineData("Enabled: true", true)]
        [InlineData("Enabled*: true", true)]
        [InlineData("Enabled: false", false)]
        public void AddsStrideVirtualRealityForACompositorWithVROn(string enabled, bool adds)
        {
            WriteCompositor($$"""
                        VRSettings:
                            {{enabled}}
                            RequiredApis: {}
                            Overlays: {}
                """);

            var (context, log) = Upgrade(EngineReference);

            Assert.Equal(adds, PackageReferences(context).Any(x => x.Include == "Stride.VirtualReality"));
            Assert.Equal(adds, context.IsDirty);
            if (adds)
            {
                var vr = PackageReferences(context).Single(x => x.Include == "Stride.VirtualReality");
                Assert.Equal("4.5.0", vr.Metadata.Single(x => x.Name == "Version").Value);
                Assert.Equal("none", vr.Metadata.Single(x => x.Name == "PrivateAssets").Value);
                Assert.Contains(log.Messages, m => m.Type == LogMessageType.Info && m.Text.Contains("Stride.VirtualReality", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void AddsStrideVirtualRealityForACompositorWithAnApi()
        {
            // Turned off but configured: the compositor's upgrade keeps a provider, whose type is in the package
            WriteCompositor("""
                        VRSettings:
                            Enabled: false
                            RequiredApis:
                                aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa:
                                    Api: OpenVR
                                    ResolutionScale: 1.0
                            Overlays: {}
                """);

            var (context, _) = Upgrade(EngineReference);

            Assert.Contains(PackageReferences(context), x => x.Include == "Stride.VirtualReality");
        }

        [Fact]
        public void AddsStrideVirtualRealityForAnUpgradedCompositor()
        {
            // Upgraded again: the compositor already has its provider
            WriteCompositor("""
                        VirtualReality*: !Stride.VirtualReality.VRHeadsetProvider,Stride.VirtualReality
                            Enabled: true
                """);

            var (context, _) = Upgrade(EngineReference);

            Assert.Contains(PackageReferences(context), x => x.Include == "Stride.VirtualReality");
        }

        [Theory]
        [InlineData("using Stride.VirtualReality;\nclass Player { }")]
        [InlineData("class Player { object A(object game) => ((Stride.VirtualReality.VRDeviceSystem)game); }")]
        [InlineData("class Player { bool A(dynamic renderer) => renderer.VRSettings.Enabled; }")]
        public void AddsStrideVirtualRealityForCodeThatUsesVR(string code)
        {
            File.WriteAllText(Path.Combine(directory, "Player.cs"), code);

            var (context, _) = Upgrade(EngineReference);

            Assert.Contains(PackageReferences(context), x => x.Include == "Stride.VirtualReality");
        }

        [Fact]
        public void LeavesAProjectThatDoesNotUseVR()
        {
            File.WriteAllText(Path.Combine(directory, "Player.cs"), "// VRSettings in a comment\nclass Player { string A() => \"Stride.VirtualReality\"; }");

            var (context, log) = Upgrade(EngineReference);

            Assert.DoesNotContain(PackageReferences(context), x => x.Include == "Stride.VirtualReality");
            Assert.False(context.IsDirty);
            Assert.DoesNotContain(log.Messages, m => m.Type == LogMessageType.Warning);
        }

        [Fact]
        public void KeepsAnExistingStrideVirtualReality()
        {
            File.WriteAllText(Path.Combine(directory, "Player.cs"), "using Stride.VirtualReality;");

            var (context, _) = Upgrade("""
                <Project>
                  <ItemGroup>
                    <PackageReference Include="Stride.Engine" Version="4.5.0" />
                    <PackageReference Include="stride.virtualreality" Version="4.5.0" />
                    <Compile Include="Player.cs" />
                  </ItemGroup>
                </Project>
                """);

            Assert.Single(PackageReferences(context), x => string.Equals(x.Include, "Stride.VirtualReality", StringComparison.OrdinalIgnoreCase));
            Assert.False(context.IsDirty);
        }

        [Fact]
        public void LeavesTheReferenceToAddWhenStrideEngineComesFromAnImportedFile()
        {
            File.WriteAllText(Path.Combine(directory, "Player.cs"), "using Stride.VirtualReality;");
            File.WriteAllText(Path.Combine(directory, "Engine.props"), """
                <Project>
                  <ItemGroup>
                    <PackageReference Include="Stride.Engine" Version="4.5.0" />
                  </ItemGroup>
                </Project>
                """);

            var (context, _) = Upgrade("""
                <Project>
                  <Import Project="Engine.props" />
                  <ItemGroup>
                    <Compile Include="Player.cs" />
                  </ItemGroup>
                </Project>
                """);

            Assert.DoesNotContain(PackageReferences(context), x => x.Include == "Stride.VirtualReality");
            var unit = Assert.Single(context.FailedUnits);
            Assert.Contains("add a Stride.VirtualReality reference", unit.Error, StringComparison.Ordinal);
        }

        private void WriteCompositor(string forwardRendererMembers)
        {
            File.WriteAllText(Path.Combine(directory, "GraphicsCompositor.sdgfxcomp"), $$"""
                !GraphicsCompositorAsset
                Id: b346de3e-0e4b-4ee8-ab7a-5d75b37fe309
                SerializedVersion: {Stride: 3.1.0.3}
                Tags: []
                SharedRenderers:
                    60459475d3a3adaf2d1ba5d99913ca75: !Stride.Rendering.Compositing.ForwardRenderer,Stride.Engine
                        Id: 9a1a1b48-3cd9-4a5a-8bd1-a7d6ce2a8f6e
                {{forwardRendererMembers}}
                        MSAALevel: None
                """);
        }

        private static ProjectItemElement[] PackageReferences(ProjectUpgradeContext context)
            => context.Project.Xml.Items.Where(x => x.ItemType == "PackageReference").ToArray();

        private (ProjectUpgradeContext Context, LoggerResult Log) Upgrade(string projectXml)
        {
            var path = Path.Combine(directory, "Game.csproj");
            File.WriteAllText(path, projectXml);
            var project = new Project(path, null, null, new Microsoft.Build.Evaluation.ProjectCollection());
            var log = new LoggerResult();
            var context = new ProjectUpgradeContext(project, null!, new UFile(path), log);
            StridePackageUpgrader.UpgradeVirtualRealityPackage(context);
            return (context, log);
        }
    }
}
