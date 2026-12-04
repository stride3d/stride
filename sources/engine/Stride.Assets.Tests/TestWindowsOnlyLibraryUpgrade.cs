// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// The 4.5.9 project upgrade: a library that targets Windows only asks for the asset compiler and Game Studio to load it.
    /// </summary>
    public class TestWindowsOnlyLibraryUpgrade : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-windows-library-upgrade-{Guid.NewGuid():N}");

        public TestWindowsOnlyLibraryUpgrade()
        {
            Directory.CreateDirectory(directory);
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Theory]
        [InlineData("<TargetFramework>net10.0-windows</TargetFramework>")]
        [InlineData("<TargetFrameworks>net10.0-windows;net10.0-windows10.0.19041.0</TargetFrameworks>")]
        public void SetsTheFlagOnAWindowsOnlyLibrary(string properties)
        {
            var (context, log) = Upgrade(properties);

            Assert.Equal("true", context.Project.Xml.Properties.Single(x => x.Name == SolutionProject.ContainsAssetTypesProperty).Value);
            Assert.True(context.IsDirty);
            Assert.Contains(log.Messages, m => m.Type == LogMessageType.Info && m.Text.Contains("StrideContainsAssetTypes", StringComparison.Ordinal));
        }

        [Theory]
        // A plain netX.0 build is loaded by default, in any position
        [InlineData("<TargetFramework>net10.0</TargetFramework>")]
        [InlineData("<TargetFrameworks>net10.0-windows;net10.0</TargetFrameworks>")]
        // Mobile builds are never loaded
        [InlineData("<TargetFrameworks>net10.0-windows;net10.0-android</TargetFrameworks>")]
        // The project already says, or is a companion project
        [InlineData("<TargetFramework>net10.0-windows</TargetFramework><StrideContainsAssetTypes>false</StrideContainsAssetTypes>")]
        [InlineData("<TargetFramework>net10.0-windows</TargetFramework><StrideContainsAssetTypes>true</StrideContainsAssetTypes>")]
        [InlineData("<TargetFramework>net10.0-windows</TargetFramework><StridePackageKind>Editor</StridePackageKind>")]
        // An executable opts in, as it did before
        [InlineData("<TargetFramework>net10.0-windows</TargetFramework><OutputType>WinExe</OutputType>")]
        public void LeavesTheOtherProjects(string properties)
        {
            var (context, log) = Upgrade(properties);

            Assert.False(context.IsDirty);
            Assert.Empty(log.Messages);
        }

        [Fact]
        public void IgnoresTheDefaultThatTheOldPackageTargetsGave()
        {
            // Before 4.5.9, the targets of Stride.Core set StrideContainsAssetTypes for every project of a consumer: a project
            // restored before the upgrade still imports them
            var packageRoot = Path.Combine(directory, "packages");
            Directory.CreateDirectory(Path.Combine(packageRoot, "stride.core"));
            File.WriteAllText(Path.Combine(packageRoot, "stride.core", "Stride.AssetBuildManifest.targets"), """
                <Project>
                  <PropertyGroup>
                    <StrideContainsAssetTypes Condition="'$(StrideContainsAssetTypes)' == ''">true</StrideContainsAssetTypes>
                  </PropertyGroup>
                </Project>
                """);
            var (context, _) = Upgrade($"""
                <TargetFramework>net10.0-windows</TargetFramework>
                <NuGetPackageRoot>{packageRoot}{Path.DirectorySeparatorChar}</NuGetPackageRoot>
                </PropertyGroup>
                <Import Project="{Path.Combine(packageRoot, "stride.core", "Stride.AssetBuildManifest.targets")}" />
                <PropertyGroup>
                """);

            Assert.True(context.IsDirty);
            Assert.Equal("true", context.Project.Xml.Properties.Single(x => x.Name == SolutionProject.ContainsAssetTypesProperty).Value);
        }

        private (ProjectUpgradeContext Context, LoggerResult Log) Upgrade(string properties)
        {
            var path = Path.Combine(directory, $"Library{Guid.NewGuid():N}.csproj");
            File.WriteAllText(path, $"""
                <Project>
                  <PropertyGroup>
                    {properties}
                  </PropertyGroup>
                </Project>
                """);
            var project = new Project(path, null, null, new Microsoft.Build.Evaluation.ProjectCollection());
            var log = new LoggerResult();
            var context = new ProjectUpgradeContext(project, null!, new UFile(path), log);
            StridePackageUpgrader.UpgradeWindowsOnlyLibrary(context);
            return (context, log);
        }
    }
}
