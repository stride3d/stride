// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// The references of a project raised by hand (a NuGet update) go back to the version its record names, before its upgrade.
    /// </summary>
    public sealed class TestDowngradeProjectReferences : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("stride-downgrade-references-").FullName;

        public TestDowngradeProjectReferences()
        {
            Stride.Core.Assets.PackageSessionPublicHelper.FindAndSetMSBuildVersion();
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Theory]
        [InlineData("4.5.4-beta", "Stride.XunitRunner")]
        // The test runner had its old name before 4.5
        [InlineData("4.4.3", "xunit.runner.stride")]
        public void TheStrideReferencesGoBackToTheVersionOfTheRecord(string fromVersion, string runner)
        {
            var path = WriteProject("""
                <PackageReference Include="Stride.Engine" Version="4.5.9" />
                <PackageReference Include="Stride.Audio" Version="4.5.9" PrivateAssets="none" />
                <PackageReference Include="Stride.XunitRunner" Version="4.5.9" />
                <PackageReference Include="Stride.CommunityToolkit" Version="2.0.0" />
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                """);

            Assert.True(new StridePackageUpgrader().DowngradeProjectReferences(new UFile(path), fromVersion, null, new LoggerResult()));

            var references = XDocument.Load(path).Descendants("PackageReference").ToDictionary(x => (string)x.Attribute("Include")!, x => (string)x.Attribute("Version")!);
            Assert.Equal(fromVersion, references["Stride.Engine"]);
            // The references the upgrade adds stay, as their steps add them only when missing
            Assert.Equal(fromVersion, references["Stride.Audio"]);
            Assert.Equal(fromVersion, references[runner]);
            Assert.Equal("2.0.0", references["Stride.CommunityToolkit"]);
            Assert.Equal("13.0.3", references["Newtonsoft.Json"]);
        }

        [Fact]
        public void AReferenceOfAnImportedFileLeavesTheProjectAsItIs()
        {
            File.WriteAllText(Path.Combine(directory, "Stride.props"), """
                <Project>
                  <ItemGroup>
                    <PackageReference Include="Stride.Core" Version="4.5.9" />
                  </ItemGroup>
                </Project>
                """);
            var path = WriteProject("""
                <PackageReference Include="Stride.Engine" Version="4.5.9" />
                """, """<Import Project="Stride.props" />""");
            var before = File.ReadAllText(path);

            Assert.False(new StridePackageUpgrader().DowngradeProjectReferences(new UFile(path), "4.5.4", null, new LoggerResult()));
            Assert.Equal(before, File.ReadAllText(path));
        }

        private string WriteProject(string items, string import = "")
        {
            var path = Path.Combine(directory, "Game.csproj");
            File.WriteAllText(path, $"""
                <Project>
                  {import}
                  <ItemGroup>
                    {items}
                  </ItemGroup>
                </Project>
                """);
            return path;
        }
    }
}
