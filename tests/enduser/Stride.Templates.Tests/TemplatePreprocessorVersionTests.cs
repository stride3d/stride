// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Xml.Linq;
using Stride.Core.Diagnostics;
using Stride.TemplateGenerator;
using Xunit;

namespace Stride.Templates.Tests;

/// <summary>
/// The engine-version stamp on the Stride references of a sample: a version given by an MSBuild property, the packages of
/// listed projects, and the versions written as numbers.
/// </summary>
public sealed class TemplatePreprocessorVersionTests : IDisposable
{
    private const string EngineVersion = "4.9.9-dev1";

    private readonly TemplateWorkspace workspace = new();

    public void Dispose() => workspace.Dispose();

    [Fact]
    public void AVersionGivenByAPropertyGetsTheEngineVersion()
    {
        Sample("""
            <PackageReference Include="Stride.Engine" Version="$(AcmeStrideVersion)" />
            <PackageReference Include="Stride.Physics">
              <Version>$(AcmeStrideVersion)</Version>
            </PackageReference>
            """);

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        Assert.Equal(EngineVersion, VersionOf("Stride.Engine"));
        Assert.Equal(EngineVersion, VersionOf("Stride.Physics"));
    }

    [Fact]
    public void TheUpgradeRecordTakesTheEngineVersionThen()
    {
        Sample("""<PackageReference Include="Stride.Engine" Version="$(AcmeStrideVersion)" />""");

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        var record = Assert.Single(Elements("StrideUpgradeRecord"));
        Assert.Equal("Stride", (string?)record.Attribute("Include"));
        Assert.Equal(EngineVersion, (string?)record.Attribute("Version"));
    }

    [Fact]
    public void OtherPlaceholdersStay()
    {
        Sample("""
            <PackageReference Include="Stride.Engine" Version="$(AcmeStrideVersion)-beta" />
            <PackageReference Include="Stride.Physics" Version="$Other$" />
            <PackageReference Include="Stride.CommunityToolkit" Version="$(X)" />
            """);

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        Assert.Equal("$(AcmeStrideVersion)-beta", VersionOf("Stride.Engine"));
        Assert.Equal("$Other$", VersionOf("Stride.Physics"));
        Assert.Equal("$(X)", VersionOf("Stride.CommunityToolkit"));
    }

    [Fact]
    public void APackageOfAListedProjectIsNotStamped()
    {
        Sample("""
            <PackageReference Include="Stride.Engine" Version="4.9.9-beta" />
            <ProjectReference Include="..\..\Plugin\Stride.Acme.csproj" />
            """);
        workspace.Write("Plugin/Stride.Acme.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        var (succeeded, log) = Run(new TemplatePackageProject(workspace.FullPath("Plugin/Stride.Acme.csproj"), "Stride.Acme", "4.9.9"));

        Assert.True(succeeded, log.ToText());
        Assert.Equal("4.9.9", VersionOf("Stride.Acme"));
        Assert.Equal(EngineVersion, VersionOf("Stride.Engine"));
        // The record follows the engine's packages, not the listed one
        Assert.Equal("4.9.9-beta", (string?)Assert.Single(Elements("StrideUpgradeRecord")).Attribute("Version"));
    }

    [Fact]
    public void AConcreteVersionBehavesAsBefore()
    {
        Sample("""
            <PackageReference Include="Stride.Engine" Version="4.9.9-beta" />
            <PackageReference Include="Stride.Physics" Version="4.8.0" />
            """);

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        Assert.Equal(EngineVersion, VersionOf("Stride.Engine"));
        Assert.Equal("4.8.0", VersionOf("Stride.Physics"));
    }

    private string? VersionOf(string packageId)
    {
        var reference = Assert.Single(Elements("PackageReference"), e => (string?)e.Attribute("Include") == packageId);
        return (string?)reference.Attribute("Version") ?? reference.Elements().Single(e => e.Name.LocalName == "Version").Value;
    }

    private IEnumerable<XElement> Elements(string name)
        => XDocument.Load(workspace.FullPath("out/MyTemplate.Game/MyTemplate.Game.csproj")).Descendants().Where(e => e.Name.LocalName == name);

    // A sample template whose game project has these references.
    private void Sample(string references)
    {
        workspace.Write("Sample/Versioned.sdtpl", """
            !TemplateSample
            Id: 0a1b2c3d-0000-4000-8000-000000000040
            Name: Versioned
            Scope: Session
            DefaultOutputName: Versioned
            """);
        workspace.Write("Sample/Versioned.Game/Versioned.Game.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                {references}
              </ItemGroup>
            </Project>
            """);
        workspace.Write("Sample/Versioned.Game/Versioned.Game.sdpkg", """
            !Package
            SerializedVersion: {Assets: 3.1.0.0}
            Meta:
                Name: Versioned.Game
                Version: 1.0.0
            """);
    }

    private (bool Succeeded, LoggerResult Log) Run(params TemplatePackageProject[] packageProjects)
    {
        var log = new LoggerResult();
        var preprocessor = new TemplatePreprocessor
        {
            InputPath = workspace.FullPath("Sample"),
            OutputDirectory = workspace.FullPath("out"),
            EngineVersion = EngineVersion,
            SkipPrune = true,
        };
        preprocessor.PackageProjects.AddRange(packageProjects);
        return (preprocessor.Run(log), log);
    }
}
