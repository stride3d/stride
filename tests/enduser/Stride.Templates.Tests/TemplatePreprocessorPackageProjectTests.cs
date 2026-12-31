// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Xml.Linq;
using Stride.Core.Diagnostics;
using Stride.TemplateGenerator;
using Xunit;

namespace Stride.Templates.Tests;

/// <summary>
/// A sample's reference to a project outside it that ships as a package of its own
/// (<see cref="TemplatePreprocessor.PackageProjects"/>): the template references the package.
/// </summary>
public sealed class TemplatePreprocessorPackageProjectTests : IDisposable
{
    private readonly TemplateWorkspace workspace = new();

    public void Dispose() => workspace.Dispose();

    [Fact]
    public void AListedProjectBecomesAPackageReference()
    {
        Sample();
        Plugin();

        var (succeeded, log) = Run(Listed());

        Assert.True(succeeded, log.ToText());
        var project = XDocument.Load(Output("MyTemplate.Game/MyTemplate.Game.csproj"));
        Assert.Empty(Elements(project, "ProjectReference"));
        var reference = Assert.Single(Elements(project, "PackageReference"), e => (string?)e.Attribute("Include") == "Acme.Plugin");
        Assert.Equal("0.1.0-dev", (string?)reference.Attribute("Version"));
        // In the item group of the project reference, next to the engine's reference
        Assert.Contains(reference.Parent!.Elements(), e => (string?)e.Attribute("Include") == "Stride.Engine");
    }

    [Theory]
    [InlineData("Acme.PackUser")]
    [InlineData("PackUser.Core")]
    public void ASampleNamedLikeAPartOfAReferencedPackageIdIsAnError(string packageId)
    {
        Sample();
        Plugin();

        var (succeeded, log) = Run(new TemplatePackageProject(workspace.FullPath("Plugin/Acme.Plugin.csproj"), packageId, "0.1.0-dev"));

        Assert.False(succeeded);
        Assert.Contains($"The sample's name 'PackUser' is a part of the package id '{packageId}'", log.ToText());
    }

    [Fact]
    public void ASampleNameInsideALongerWordOfAPackageIdIsNoClash()
    {
        Sample();
        Plugin();

        var (succeeded, log) = Run(new TemplatePackageProject(workspace.FullPath("Plugin/Acme.Plugin.csproj"), "Acme.PackUsers", "0.1.0-dev"));

        Assert.True(succeeded, log.ToText());
    }

    [Fact]
    public void AListedProjectIsMatchedByFullPath()
    {
        Sample(reference: "../../Plugin/./Acme.Plugin.csproj");
        Plugin();

        var (succeeded, log) = Run(new TemplatePackageProject(workspace.FullPath("Plugin/Acme.Plugin.csproj").Replace('/', '\\'), "Acme.Plugin", "0.1.0-dev"));

        Assert.True(succeeded, log.ToText());
        var project = XDocument.Load(Output("MyTemplate.Game/MyTemplate.Game.csproj"));
        Assert.Empty(Elements(project, "ProjectReference"));
        Assert.Single(Elements(project, "PackageReference"), e => (string?)e.Attribute("Include") == "Acme.Plugin");
    }

    [Fact]
    public void TwoProjectsThatReferenceItEachGetTheReference()
    {
        Sample();
        Plugin();
        workspace.Write("Sample/PackUser.Tools/PackUser.Tools.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="..\..\Plugin\Acme.Plugin.csproj" />
              </ItemGroup>
            </Project>
            """);

        var (succeeded, log) = Run(Listed());

        Assert.True(succeeded, log.ToText());
        foreach (var path in new[] { "MyTemplate.Game/MyTemplate.Game.csproj", "MyTemplate.Tools/MyTemplate.Tools.csproj" })
        {
            var project = XDocument.Load(Output(path));
            Assert.Empty(Elements(project, "ProjectReference"));
            Assert.Single(Elements(project, "PackageReference"), e => (string?)e.Attribute("Include") == "Acme.Plugin");
        }
    }

    [Fact]
    public void AProjectThatAlreadyHasThePackageKeepsOne()
    {
        Sample(extraReference: """<PackageReference Include="Acme.Plugin" Version="0.0.9" />""");
        Plugin();

        var (succeeded, log) = Run(Listed());

        Assert.True(succeeded, log.ToText());
        var project = XDocument.Load(Output("MyTemplate.Game/MyTemplate.Game.csproj"));
        Assert.Empty(Elements(project, "ProjectReference"));
        var reference = Assert.Single(Elements(project, "PackageReference"), e => (string?)e.Attribute("Include") == "Acme.Plugin");
        Assert.Equal("0.0.9", (string?)reference.Attribute("Version"));
    }

    [Fact]
    public void AnUnlistedProjectThatIsNotAPackIsAnError()
    {
        Sample();
        Plugin();

        var (succeeded, log) = Run();

        Assert.False(succeeded);
        var error = Assert.Single(log.Messages, message => message.Type == LogMessageType.Error).Text;
        Assert.Contains("Acme.Plugin.csproj", error);
        Assert.Contains("StrideTemplatePackageProject", error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnlistedPackIsStillInlined(bool listAnother)
    {
        Sample(reference: @"..\..\Packs\Rocks\Rocks.csproj");
        workspace.Write("Packs/Rocks/Rocks.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        workspace.Write("Packs/Rocks/Assets/Rock.sdm3d", "!Model\nId: 0a1b2c3d-0000-4000-8000-000000000031\n");
        Plugin();

        var (succeeded, log) = listAnother ? Run(Listed()) : Run();

        Assert.True(succeeded, log.ToText());
        Assert.True(File.Exists(Output("Assets/Rock.sdm3d")));
        var project = XDocument.Load(Output("MyTemplate.Game/MyTemplate.Game.csproj"));
        Assert.Empty(Elements(project, "ProjectReference"));
        Assert.DoesNotContain(Elements(project, "PackageReference"), e => (string?)e.Attribute("Include") == "Acme.Plugin");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMissingProjectStillWarns(bool listAnother)
    {
        Sample(reference: @"..\..\Gone\Gone.csproj");
        Plugin();

        var (succeeded, log) = listAnother ? Run(Listed()) : Run();

        Assert.True(succeeded, log.ToText());
        Assert.Contains(log.Messages, message => message.Type == LogMessageType.Warning && message.Text.Contains("Gone.csproj", StringComparison.Ordinal));
        Assert.Empty(Elements(XDocument.Load(Output("MyTemplate.Game/MyTemplate.Game.csproj")), "ProjectReference"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFolderNextToTheSampleWhoseNameStartsLikeItIsOutsideIt(bool listed)
    {
        Sample(reference: @"..\..\Sample.Plugin\Acme.Plugin.csproj");
        workspace.Write("Sample.Plugin/Acme.Plugin.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        var (succeeded, log) = listed
            ? Run(new TemplatePackageProject(workspace.FullPath("Sample.Plugin/Acme.Plugin.csproj"), "Acme.Plugin", "0.1.0-dev"))
            : Run();

        if (listed)
        {
            Assert.True(succeeded, log.ToText());
            var project = XDocument.Load(Output("MyTemplate.Game/MyTemplate.Game.csproj"));
            Assert.Empty(Elements(project, "ProjectReference"));
            Assert.Single(Elements(project, "PackageReference"), e => (string?)e.Attribute("Include") == "Acme.Plugin");
        }
        else
        {
            Assert.False(succeeded);
            var error = Assert.Single(log.Messages, message => message.Type == LogMessageType.Error).Text;
            Assert.Contains("StrideTemplatePackageProject", error);
        }
    }

    [Fact]
    public void AListedProjectThatIsNotOnDiskBecomesAPackageReference()
    {
        Sample();

        var (succeeded, log) = Run(Listed());

        Assert.True(succeeded, log.ToText());
        var project = XDocument.Load(Output("MyTemplate.Game/MyTemplate.Game.csproj"));
        Assert.Empty(Elements(project, "ProjectReference"));
        var reference = Assert.Single(Elements(project, "PackageReference"), e => (string?)e.Attribute("Include") == "Acme.Plugin");
        Assert.Equal("0.1.0-dev", (string?)reference.Attribute("Version"));
    }

    [Fact]
    public void ThePackageReferenceKeepsTheConditionAndTheAssetsOfTheProjectReference()
    {
        Sample(referenceElement: """
            <ProjectReference Include="..\..\Plugin\Acme.Plugin.csproj" Condition="'$(UsePlugin)' == 'true'" ExcludeAssets="analyzers">
              <PrivateAssets>all</PrivateAssets>
              <ReferenceOutputAssembly>true</ReferenceOutputAssembly>
            </ProjectReference>
            """);
        Plugin();

        var (succeeded, log) = Run(Listed());

        Assert.True(succeeded, log.ToText());
        var project = XDocument.Load(Output("MyTemplate.Game/MyTemplate.Game.csproj"));
        var reference = Assert.Single(Elements(project, "PackageReference"), e => (string?)e.Attribute("Include") == "Acme.Plugin");
        Assert.Equal("'$(UsePlugin)' == 'true'", (string?)reference.Attribute("Condition"));
        Assert.Equal("analyzers", (string?)reference.Attribute("ExcludeAssets"));
        Assert.Equal("all", reference.Elements().Single(e => e.Name.LocalName == "PrivateAssets").Value);
        // Metadata of project references only is left out
        Assert.DoesNotContain(reference.Elements(), e => e.Name.LocalName == "ReferenceOutputAssembly");
    }

    private TemplatePackageProject Listed() => new(workspace.FullPath("Plugin/Acme.Plugin.csproj"), "Acme.Plugin", "0.1.0-dev");

    private static IEnumerable<XElement> Elements(XDocument project, string name) => project.Descendants().Where(e => e.Name.LocalName == name);

    // A sample template whose game project references a project outside the sample.
    private void Sample(string reference = @"..\..\Plugin\Acme.Plugin.csproj", string extraReference = "", string? referenceElement = null)
    {
        workspace.Write("Sample/PackUser.sdtpl", """
            !TemplateSample
            Id: 0a1b2c3d-0000-4000-8000-000000000030
            Name: PackUser
            Scope: Session
            DefaultOutputName: PackUser
            """);
        workspace.Write("Sample/PackUser.Game/PackUser.Game.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Stride.Engine" Version="4.9.9" />
                {referenceElement ?? $"<ProjectReference Include=\"{reference}\" />"}
                {extraReference}
              </ItemGroup>
            </Project>
            """);
        workspace.Write("Sample/PackUser.Game/PackUser.Game.sdpkg", """
            !Package
            SerializedVersion: {Assets: 3.1.0.0}
            Meta:
                Name: PackUser.Game
                Version: 1.0.0
            AssetFolders:
                -   Path: !dir ../Assets
            ResourceFolders:
                - !dir ../Resources
            """);
        workspace.Write("Sample/Assets/.keep", "");
    }

    // A code library with no Assets and no Resources folder: not an asset pack.
    private void Plugin() => workspace.Write("Plugin/Acme.Plugin.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

    private (bool Succeeded, LoggerResult Log) Run(params TemplatePackageProject[] packageProjects)
    {
        var log = new LoggerResult();
        var preprocessor = new TemplatePreprocessor { InputPath = workspace.FullPath("Sample"), OutputDirectory = workspace.FullPath("out"), SkipPrune = true };
        preprocessor.PackageProjects.AddRange(packageProjects);
        return (preprocessor.Run(log), log);
    }

    private string Output(string path) => workspace.FullPath(Path.Combine("out", path));
}
