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
            <StrideSampleTemplate Include="acme-demo" SamplePath="..\Demo Game\" />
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
        workspace.Write("Demo Game/Demo.Tests/Demo.Tests.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        workspace.Write("Demo Game/tools/make.ps1", "Write-Host make");
        Project("""<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" ExcludeFolders="Demo.Tests; tools\" />""");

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
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />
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
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />
            <StrideTemplatePackageProject Include="../Plugin Source/Acme.Plugin.csproj" PackageId="Acme.Plugin.Runtime" Version="2.0.0" />
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        AssertPluginPackage("Acme.Plugin.Runtime", "2.0.0");
    }

    [Fact]
    public void ARequirementIsResolvedThroughTheTargets()
    {
        Pack("Requires: [Acme.Plugin]");
        workspace.Write("Plugin Source/Acme.Plugin.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <PackageId>Acme.Plugin</PackageId>
                <Version>0.1.0-late</Version>
              </PropertyGroup>
            </Project>
            """);
        Project("""
            <StrideSampleTemplate Include="acme-pack-rocks" SamplePath="../Rocks" />
            <StrideTemplatePackageProject Include="../Plugin Source/Acme.Plugin.csproj" />
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        Assert.Contains("\"stride-requires\": \"Acme.Plugin/0.1.0-late\"", File.ReadAllText(Content("acme-pack-rocks/.template.config/template.json")));
    }

    [Fact]
    public void AListedProjectThatIsNotThereIsAnError()
    {
        Game();
        Project("""
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />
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
        var template = """<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />""";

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
    [InlineData("""IncludeAssets="none" """)]
    [InlineData("""IncludeAssets="contentfiles" PrivateAssets="all" """)]
    [InlineData("""IncludeAssets="contentfiles" ExcludeAssets="All" """)]
    public void AMarkerThatTheDependenciesLeaveOutIsAnError(string assets)
    {
        Game();
        Project("""<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />""",
            marker: $"""<PackageReference Include="Stride.Core" Version="4.9.9" {assets}/>""");

        var (exitCode, log) = MSBuild("StrideCheckTemplateMarker");

        Assert.NotEqual(0, exitCode);
        Assert.Contains("the package's dependencies", log);
        Assert.Contains(Marker, log);
    }

    [Theory]
    [InlineData("""<PackageReference Include="Stride.Core" IncludeAssets="contentfiles" />""", "4.9.9", true)]
    [InlineData("""<PackageReference Include="Stride.Core" IncludeAssets="contentfiles" />""", "4.9.8", false)]
    [InlineData("""<PackageReference Include="Stride.Core" VersionOverride="4.9.9" IncludeAssets="contentfiles" />""", "4.9.8", true)]
    public void TheMarkerVersionCanComeFromCentralPackageManagement(string marker, string centralVersion, bool passes)
    {
        Game();
        workspace.Write("My Templates/Directory.Packages.props", $"""
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Stride.Core" Version="{centralVersion}" />
              </ItemGroup>
            </Project>
            """);
        Project("""<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />""", marker: marker);

        var (exitCode, log) = MSBuild("StrideCheckTemplateMarker");

        Assert.Equal(passes, exitCode == 0);
        if (!passes)
            Assert.Contains("at version '4.9.8'", log);
    }

    [Theory]
    [InlineData("""PackageId="Acme.Plugin.Runtime" """)]
    [InlineData("""Version="2.0.0" """)]
    public void APackageIdOrAVersionAloneOnAListedProjectIsAnError(string metadata)
    {
        Game(pluginReference: true);
        workspace.Write("Plugin Source/Acme.Plugin.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Version>0.1.0</Version></PropertyGroup></Project>""");
        Project($"""
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />
            <StrideTemplatePackageProject Include="../Plugin Source/Acme.Plugin.csproj" {metadata}/>
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.NotEqual(0, exitCode);
        Assert.Contains("both PackageId and Version", log);
    }

    [Fact]
    public void TheAuthorReachesTheTemplatesAsWritten()
    {
        const string author = "Fun$oft \"FS\" `x` 100% & co";
        Game();
        Project("""<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />""",
            properties: $"<StrideTemplateAuthor>{System.Security.SecurityElement.Escape(author)}</StrideTemplateAuthor>");

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Content("acme-demo/.template.config/template.json")),
            new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true });
        Assert.Equal(author, json.RootElement.GetProperty("author").GetString());
    }

    [Theory]
    [InlineData("stride-thing", "Acme.Templates", true)]
    [InlineData("acme-thing", "Acme.Templates", false)]
    [InlineData("stride-thing", "Stride.Templates.X", false)]
    public void AStrideShortNameWarnsOutsideStride(string shortName, string packageId, bool warns)
    {
        Game();
        Project($"""<StrideSampleTemplate Include="{shortName}" SamplePath="../Demo Game" />""", packageId: packageId);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent");

        Assert.True(exitCode == 0, log);
        Assert.Equal(warns, log.Contains($"The template short name '{shortName}' starts with 'stride-'", StringComparison.Ordinal));
    }

    [Fact]
    public void ATemplatesProjectAnswersItsIdentity()
    {
        // The late version, as the engine's own version suffix: PackageVersion changes in a target
        Project("", properties: "<Version>1.2.0</Version><GetPackageVersionDependsOn>$(GetPackageVersionDependsOn);AcmeLateVersion</GetPackageVersionDependsOn>",
            targets: "<Target Name=\"AcmeLateVersion\"><PropertyGroup><PackageVersion>1.2.0-late</PackageVersion></PropertyGroup></Target>");

        var (exitCode, log) = MSBuild("GetStridePackageIdentity", "-getTargetResult:GetStridePackageIdentity");

        Assert.True(exitCode == 0, log);
        using var json = System.Text.Json.JsonDocument.Parse(log[log.IndexOf('{')..(log.LastIndexOf('}') + 1)]);
        var identity = Assert.Single(json.RootElement.GetProperty("TargetResults").GetProperty("GetStridePackageIdentity").GetProperty("Items").EnumerateArray());
        Assert.Equal("Acme.Templates", identity.GetProperty("Identity").GetString());
        Assert.Equal("1.2.0-late", identity.GetProperty("Version").GetString());
        Assert.Equal("Templates", identity.GetProperty("Kind").GetString());
        Assert.Equal("", identity.GetProperty("Toolkit").GetString());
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
        DesktopHeads();
        Pack();
        Project("""
            <StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />
            <StrideSampleTemplate Include="acme-pack-rocks" SamplePath="../Rocks" />
            """);

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent", $"-p:StrideVerifyTemplates={verify}");

        Assert.True(exitCode == 0, log);
        var host = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
        Assert.Equal(verify, log.Contains($"Template 'acme-demo': built TemplateCheck.Game, TemplateCheck.{host}", StringComparison.Ordinal));
        Assert.Equal(verify, log.Contains("Template 'acme-pack-rocks' is an asset pack", StringComparison.Ordinal));
        Assert.False(Directory.Exists(workspace.FullPath("My Templates/obj/template-verify/acme-demo")));
    }

    [Fact]
    public void TheVerifyFolderNeedsNoTrailingSeparator()
    {
        Game(gameProject: """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        DesktopHeads();
        Project("""<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />""");
        workspace.Write("checks/acme-demo/mine.txt", "not the verifier's");

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent", "-p:StrideVerifyTemplates=true", "-p:StrideVerifyTemplatesPath=../checks");

        // The folder of that name is not one the verifier made: it is left as it is.
        Assert.NotEqual(0, exitCode);
        Assert.Contains("mine.txt", Directory.EnumerateFiles(workspace.FullPath("checks/acme-demo")).Select(Path.GetFileName));
        Assert.False(Directory.Exists(workspace.FullPath("checksacme-demo")));

        File.Delete(workspace.FullPath("checks/acme-demo/mine.txt"));
        (exitCode, log) = MSBuild("StrideGenerateTemplateContent", "-p:StrideVerifyTemplates=true", "-p:StrideVerifyTemplatesPath=../checks");

        Assert.True(exitCode == 0, log);
        Assert.Contains("Template 'acme-demo': built TemplateCheck.Game", log);
    }

    [Fact]
    public void AVerifyBuildArgumentCanEndWithABackslash()
    {
        // A game library that builds only when it gets the argument as written: on Windows, a backslash before a
        // closing quote would escape it. Elsewhere, MSBuild turns the backslashes of an item into slashes.
        Game(gameProject: """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Target Name="AcmeCheckFeed" BeforeTargets="Build">
                <PropertyGroup>
                  <AcmeFeedSeen>$(AcmeFeed.Replace('/', '\'))</AcmeFeedSeen>
                </PropertyGroup>
                <Error Condition="'$(AcmeFeedSeen)' != 'C:\feed\'" Text="AcmeFeed is [$(AcmeFeed)]" />
              </Target>
            </Project>
            """);
        DesktopHeads();
        Project("""<StrideSampleTemplate Include="acme-demo" SamplePath="../Demo Game" />""");

        var (exitCode, log) = MSBuild("StrideGenerateTemplateContent", "-p:StrideVerifyTemplates=true", @"-p:StrideVerifyTemplatesBuildArguments=-p:AcmeFeed=C:\feed\");

        Assert.True(exitCode == 0, log);
        Assert.Contains("Template 'acme-demo': built TemplateCheck.Game", log);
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
        workspace.Write("Demo Game/Demo.sdtpl", """
            !TemplateSample
            Name: Demo
            Scope: Session
            DefaultOutputName: Demo
            """);
        workspace.Write("Demo Game/Demo.Game/Demo.Game.csproj", gameProject ?? $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Stride.Engine" Version="$(AcmeStrideVersion)" />
                {(pluginReference ? """<ProjectReference Include="..\..\Plugin Source\Acme.Plugin.csproj" />""" : "")}
              </ItemGroup>
            </Project>
            """);
        workspace.Write("Demo Game/Demo.Game/Demo.Game.sdpkg", """
            !Package
            SerializedVersion: {Assets: 3.1.0.0}
            Meta:
                Name: Demo.Game
                Version: 1.0.0
            """);
    }

    // The platform projects of the sample, which build without Stride's packages: the verify step builds the one of
    // this machine, and New Game's (which reference Stride) would take the place of a missing one
    private void DesktopHeads()
    {
        foreach (var platform in new[] { "Windows", "Linux", "macOS" })
        {
            workspace.Write($"Demo Game/Demo.{platform}/Demo.{platform}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
        }
    }

    private void Pack(string requires = "")
    {
        workspace.Write("Rocks/Rocks.sdtpl", $"""
            !TemplateAssetPack
            Name: Rocks
            Scope: Package
            {requires}
            """);
        workspace.Write("Rocks/Assets/Rock.sdm3d", "!Model\nId: 0a1b2c3d-0000-4000-8000-000000000061\n");
    }

    // The template project, in "My Templates": the general targets from the source tree, the generator built with the tests.
    private void Project(string templates, string marker = Marker, string packageId = "Acme.Templates", string properties = "", string targets = "")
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
              {targets}
            </Project>
            """);
    }

    private (int ExitCode, string Log) MSBuild(string target, params string[] arguments)
        => DotnetCommand.Run(output, workspace.FullPath("My Templates"), ["msbuild", "Acme.Templates.csproj", $"-t:{target}", "-nologo", "-v:m", .. arguments]);

    private string Content(string path) => workspace.FullPath(Path.Combine("My Templates", "obj", "template-content", path));
}
