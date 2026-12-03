// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// The 4.5.8 project upgrade: an executable that names no platform gets the platform of the machine that upgrades it.
    /// </summary>
    public class TestPortableExecutableUpgrade : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-portable-upgrade-{Guid.NewGuid():N}");

        public TestPortableExecutableUpgrade()
        {
            Directory.CreateDirectory(directory);
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        // A code-only game, as the toolkit's "Engine Only" page made it for 4.4
        private const string CodeOnlyGame = """
            <Project>
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """;

        [Fact]
        public void GivesTheWindowsFrameworkOnWindows()
        {
            var (context, log) = Upgrade(CodeOnlyGame, PlatformType.Windows);

            Assert.Equal("net10.0-windows", Property(context, "TargetFramework"));
            Assert.DoesNotContain(context.Project.Xml.Properties, x => x.Name == "StridePlatform");
            Assert.True(context.IsDirty);
            Assert.Contains(log.Messages, m => m.Type == LogMessageType.Info && m.Text.Contains("net10.0-windows", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(PlatformType.Linux)]
        [InlineData(PlatformType.macOS)]
        public void SetsStridePlatformOnLinuxAndMacOS(PlatformType host)
        {
            var (context, _) = Upgrade(CodeOnlyGame, host);

            Assert.Equal("net10.0", Property(context, "TargetFramework"));
            Assert.Equal(host.ToString(), Property(context, "StridePlatform"));
            Assert.True(context.IsDirty);
        }

        [Fact]
        public void GivesThePlatformOnlyToTheFrameworksWithout()
        {
            var project = """
                <Project>
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFrameworks>net10.0;net10.0-android</TargetFrameworks>
                  </PropertyGroup>
                </Project>
                """;

            var (windows, _) = Upgrade(project, PlatformType.Windows);
            Assert.Equal("net10.0-windows;net10.0-android", Property(windows, "TargetFrameworks"));

            var (linux, _) = Upgrade(project, PlatformType.Linux);
            var stridePlatform = linux.Project.Xml.Properties.Single(x => x.Name == "StridePlatform");
            Assert.Equal("Linux", stridePlatform.Value);
            Assert.Equal("'$(TargetFramework)' == 'net10.0'", stridePlatform.Condition);
        }

        [Theory]
        [InlineData("<TargetFramework>net10.0-windows</TargetFramework>")]
        [InlineData("<TargetFramework>net10.0</TargetFramework><RuntimeIdentifier>linux-x64</RuntimeIdentifier>")]
        [InlineData("<TargetFramework>net10.0</TargetFramework><StridePlatform>Linux</StridePlatform>")]
        [InlineData("<TargetFramework>net10.0</TargetFramework><StrideGraphicsApi>Vulkan</StrideGraphicsApi>")]
        public void LeavesAnExecutableThatNamesItsPlatformOrAsksForVulkan(string properties)
        {
            var (context, log) = Upgrade($"""
                <Project>
                  <PropertyGroup>
                    <OutputType>WinExe</OutputType>
                    {properties}
                  </PropertyGroup>
                </Project>
                """, PlatformType.Windows);

            Assert.False(context.IsDirty);
            Assert.Empty(log.Messages);
        }

        [Fact]
        public void LeavesALibrary()
        {
            var (context, _) = Upgrade("""
                <Project>
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """, PlatformType.Windows);

            Assert.False(context.IsDirty);
        }

        [Fact]
        public void IgnoresThePlatformThatTheOldPackageTargetsGave()
        {
            // Before 4.5.8, the targets of Stride.Core gave a project with no platform the platform of the machine that builds,
            // and Stride.Graphics its default graphics API: a project restored before the upgrade still imports them
            var packageRoot = Path.Combine(directory, "packages");
            Directory.CreateDirectory(Path.Combine(packageRoot, "stride.core"));
            File.WriteAllText(Path.Combine(packageRoot, "stride.core", "Stride.Core.targets"), """
                <Project>
                  <PropertyGroup>
                    <StridePlatform Condition="'$(StridePlatform)' == ''">Windows</StridePlatform>
                    <StrideGraphicsApi Condition="'$(StrideGraphicsApi)' == ''">Direct3D11</StrideGraphicsApi>
                  </PropertyGroup>
                </Project>
                """);
            var (context, _) = Upgrade($"""
                <Project>
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <NuGetPackageRoot>{packageRoot}{Path.DirectorySeparatorChar}</NuGetPackageRoot>
                  </PropertyGroup>
                  <Import Project="{Path.Combine(packageRoot, "stride.core", "Stride.Core.targets")}" />
                </Project>
                """, PlatformType.Windows);

            Assert.Equal("net10.0-windows", Property(context, "TargetFramework"));
        }

        [Fact]
        public void ReportsAFrameworkFromAnImportedFileOnWindows()
        {
            // As from a Directory.Build.props: nothing in the project file to change
            File.WriteAllText(Path.Combine(directory, "Framework.props"), """
                <Project>
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            var (context, _) = Upgrade("""
                <Project>
                  <Import Project="Framework.props" />
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                  </PropertyGroup>
                </Project>
                """, PlatformType.Windows);

            Assert.False(context.IsDirty);
            var unit = Assert.Single(context.FailedUnits);
            Assert.Contains("imported file", unit.Error, StringComparison.Ordinal);
        }

        private static string Property(ProjectUpgradeContext context, string name)
            => context.Project.Xml.Properties.Single(x => x.Name == name).Value;

        private (ProjectUpgradeContext Context, LoggerResult Log) Upgrade(string projectXml, PlatformType host)
        {
            var path = Path.Combine(directory, $"Game{Guid.NewGuid():N}.csproj");
            File.WriteAllText(path, projectXml);
            var project = new Project(path, null, null, new Microsoft.Build.Evaluation.ProjectCollection());
            var log = new LoggerResult();
            var context = new ProjectUpgradeContext(project, null!, new UFile(path), log);
            StridePackageUpgrader.UpgradePortableExecutable(context, host);
            return (context, log);
        }
    }
}
