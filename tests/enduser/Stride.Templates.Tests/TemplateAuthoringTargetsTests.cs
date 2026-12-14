// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Xml.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Templates.Tests;

/// <summary>
/// The general template targets of Stride.Templates.Build, imported from the source tree by a template project of a third
/// party, in a folder whose name has a space.
/// </summary>
public sealed class TemplateAuthoringTargetsTests : IDisposable
{
    private const string EngineVersion = "4.9.9";
    private const string Marker = """<PackageReference Include="Stride.Core" Version="4.9.9" IncludeAssets="contentfiles" />""";

    private readonly TemplateWorkspace workspace = new();
    private readonly ITestOutputHelper output;
    private readonly string repoRoot = DotnetCommand.FindRepoRoot();

    public TemplateAuthoringTargetsTests(ITestOutputHelper output) => this.output = output;

    public void Dispose() => workspace.Dispose();

    [Fact]
    public void AGameAndAPackAreGenerated()
    {
        Game();
        Pack();
        Project("""
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo" />
            <StrideSampleTemplate Include="acme-pack-rocks" SamplePath="../Rocks" />
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        Assert.True(File.Exists(Content("acme-demo/.template.config/template.json")));
        Assert.True(File.Exists(Content("acme-pack-rocks/.template.config/template.json")));
        Assert.Equal(2, File.ReadAllText(Content("templates.sdtpls")).Split("\n---").Length);
        var game = File.ReadAllText(Content("acme-demo/.template.config/template.json"));
        Assert.Contains("\"author\": \"Acme Games\"", game);
        Assert.Contains("\"identity\": \"Acme.Templates.acme-demo\"", game);
    }

    [Fact]
    public void ExcludeFoldersReachesTheGenerator()
    {
        Game();
        workspace.Write("Demo/Demo.Tests/Demo.Tests.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        workspace.Write("Demo/tools/make.ps1", "Write-Host make");
        Project("""<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo" ExcludeFolders="Demo.Tests; tools\" />""");

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        Assert.True(File.Exists(Content("acme-demo/MyTemplate.Game/MyTemplate.Game.csproj")));
        Assert.False(Directory.Exists(Content("acme-demo/MyTemplate.Tests")));
        Assert.False(Directory.Exists(Content("acme-demo/tools")));
    }

    [Theory]
    [InlineData("<TargetFramework>net10.0</TargetFramework>")]
    [InlineData("<TargetFrameworks>net10.0;net8.0</TargetFrameworks>")]
    public void AListedProjectIsReadFromTheProject(string targetFramework)
    {
        Game(pluginReference: true);
        workspace.Write("Plugin Source/Acme.Plugin.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                {targetFramework}
                <PackageId>Acme.Plugin</PackageId>
                <Version>0.1.0</Version>
                <GetPackageVersionDependsOn>$(GetPackageVersionDependsOn);AcmeLateVersion</GetPackageVersionDependsOn>
              </PropertyGroup>
              <Target Name="AcmeLateVersion">
                <PropertyGroup>
                  <PackageVersion>0.1.0-late</PackageVersion>
                </PropertyGroup>
              </Target>
            </Project>
            """);
        Project("""
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo" />
            <StrideTemplatePackageProject Include="../Plugin Source/Acme.Plugin.csproj" />
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        AssertPluginPackage("Acme.Plugin", "0.1.0-late");
    }

    [Fact]
    public void TheMetadataOfAListedProjectWins()
    {
        Game(pluginReference: true);
        workspace.Write("Plugin Source/Acme.Plugin.csproj", "not a project");
        Project("""
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo" />
            <StrideTemplatePackageProject Include="../Plugin Source/Acme.Plugin.csproj" PackageId="Acme.Plugin.Runtime" Version="2.0.0" />
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        AssertPluginPackage("Acme.Plugin.Runtime", "2.0.0");
    }

    [Fact]
    public void AListedProjectThatIsNotThereIsAnError()
    {
        Game();
        Project("""
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo" />
            <StrideTemplatePackageProject Include="../Plugin Source/Missing.csproj" />
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.NotEqual(0, exitCode);
        Assert.Contains("error", log);
        Assert.Contains("Missing.csproj", log);
    }

    [Fact]
    public void TheMarkerIsChecked()
    {
        Game();
        var template = """<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo" />""";

        Project(template, marker: "");
        var (exitCode, log) = MSBuild("StrideCheckTemplateMarker");
        Assert.NotEqual(0, exitCode);
        Assert.Contains("""<PackageReference Include="Stride.Core" Version="4.9.9" IncludeAssets="contentfiles" />""", log);

        Project(template, marker: Marker.Replace("4.9.9", "4.9.8"));
        (exitCode, log) = MSBuild("StrideCheckTemplateMarker");
        Assert.NotEqual(0, exitCode);
        Assert.Contains("4.9.8", log);
        Assert.Contains("4.9.9", log);

        Project(template);
        (exitCode, log) = MSBuild("StrideCheckTemplateMarker");
        Assert.True(exitCode == 0, log);

        Project(template, marker: Marker.Replace("4.9.9", "$(V)"), properties: "<V>4.9.9</V>");
        (exitCode, log) = MSBuild("StrideCheckTemplateMarker");
        Assert.True(exitCode == 0, log);

        Project(template, marker: "", properties: "<StrideTemplateMarkerCheck>false</StrideTemplateMarkerCheck>");
        (exitCode, log) = MSBuild("StrideCheckTemplateMarker");
        Assert.True(exitCode == 0, log);
    }

    [Theory]
    [InlineData("stride-thing", "Acme.Templates", true)]
    [InlineData("acme-thing", "Acme.Templates", false)]
    [InlineData("stride-thing", "Stride.Templates.X", false)]
    public void AStrideShortNameWarnsOutsideStride(string shortName, string packageId, bool warns)
    {
        Game();
        Project($"""<StrideSampleTemplate Include="{shortName}" SamplePath="../Demo" />""", packageId: packageId);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        Assert.Equal(warns, log.Contains($"warning", StringComparison.Ordinal) && log.Contains(shortName, StringComparison.Ordinal));
    }

    [Fact]
    public void NoTemplateIsAnError()
    {
        Project("");

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.NotEqual(0, exitCode);
        Assert.Contains("StrideSampleTemplate", log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StrideVerifyTemplatesBuildsAGameFromEachTemplate(bool verify)
    {
        // A game library that builds without Stride's packages
        Game(gameProject: """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        Pack();
        Project("""
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo" />
            <StrideSampleTemplate Include="acme-pack-rocks" SamplePath="../Rocks" />
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent", $"-p:StrideVerifyTemplates={verify}");

        Assert.True(exitCode == 0, log);
        Assert.Equal(verify, log.Contains("Template 'acme-demo': built TemplateCheck.Game", StringComparison.Ordinal));
        Assert.Equal(verify, log.Contains("Template 'acme-pack-rocks' is an asset pack", StringComparison.Ordinal));
        Assert.False(Directory.Exists(workspace.FullPath("My Templates/obj/template-verify/acme-demo")));
    }

    private void AssertPluginPackage(string packageId, string version)
    {
        var project = XDocument.Load(Content("acme-demo/MyTemplate.Game/MyTemplate.Game.csproj"));
        Assert.DoesNotContain(project.Descendants(), e => e.Name.LocalName == "ProjectReference");
        var reference = Assert.Single(project.Descendants(), e => e.Name.LocalName == "PackageReference" && (string?)e.Attribute("Include") == packageId);
        Assert.Equal(version, (string?)reference.Attribute("Version"));
    }

    // A game sample: a package and its project, with a reference to the plugin's project when asked.
    private void Game(bool pluginReference = false, string? gameProject = null)
    {
        workspace.Write("Demo/Demo.sdtpl", """
            !TemplateSample
            Name: Demo
            Scope: Session
            DefaultOutputName: Demo
            """);
        workspace.Write("Demo/Demo.Game/Demo.Game.csproj", gameProject ?? $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Stride.Engine" Version="$(AcmeStrideVersion)" />
                {(pluginReference ? """<ProjectReference Include="..\..\Plugin Source\Acme.Plugin.csproj" />""" : "")}
              </ItemGroup>
            </Project>
            """);
        workspace.Write("Demo/Demo.Game/Demo.Game.sdpkg", """
            !Package
            SerializedVersion: {Assets: 3.1.0.0}
            Meta:
                Name: Demo.Game
                Version: 1.0.0
            """);
    }

    private void Pack()
    {
        workspace.Write("Rocks/Rocks.sdtpl", """
            !TemplateAssetPack
            Name: Rocks
            Scope: Package
            """);
        workspace.Write("Rocks/Assets/Rock.sdm3d", "!Model\nId: 0a1b2c3d-0000-4000-8000-000000000061\n");
    }

    // The template project, in "My Templates": the general targets from the source tree, the generator built with the tests.
    private void Project(string templates, string marker = Marker, string packageId = "Acme.Templates", string properties = "")
    {
        var build = Path.Combine(repoRoot, "sources", "templates", "Stride.Templates.Build", "build");
        workspace.Write("My Templates/Acme.Templates.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="{build}/Stride.Templates.Build.props" />
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <PackageId>{packageId}</PackageId>
                <Authors>Acme Games</Authors>
                <StrideTemplateGeneratorDll>{Path.Combine(AppContext.BaseDirectory, "Stride.TemplateGenerator.dll")}</StrideTemplateGeneratorDll>
                <StrideTemplatePlatformsPath>{Path.Combine(repoRoot, "samples", "NewGame", "NewGame")}</StrideTemplatePlatformsPath>
                <StrideTemplatesEngineVersion>{EngineVersion}</StrideTemplatesEngineVersion>
                <StrideTemplatesSkipPrune>true</StrideTemplatesSkipPrune>
                {properties}
              </PropertyGroup>
              <ItemGroup>
                {marker}
              </ItemGroup>
              <ItemGroup>
                {templates}
              </ItemGroup>
              <Import Project="{build}/Stride.Templates.Build.targets" />
            </Project>
            """);
    }

    private (int ExitCode, string Log) MSBuild(string target, params string[] arguments)
        => DotnetCommand.Run(output, workspace.FullPath("My Templates"), ["msbuild", "Acme.Templates.csproj", $"-t:{target}", "-nologo", "-v:m", .. arguments]);

    private string Content(string path) => workspace.FullPath(Path.Combine("My Templates", "obj", "template-content", path));
}
