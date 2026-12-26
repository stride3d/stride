// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.TemplateGenerator;
using Xunit;

namespace Stride.Templates.Tests;

/// <summary>
/// The folders of a sample that its template leaves out (<see cref="TemplatePreprocessor.ExcludeFolders"/>).
/// </summary>
public sealed class TemplatePreprocessorExcludeTests : IDisposable
{
    private readonly TemplateWorkspace workspace = new();

    public void Dispose() => workspace.Dispose();

    [Fact]
    public void AnExcludedFolderIsNotStaged()
    {
        Sample();
        workspace.Write("Sample/Shipped.Tests/Shipped.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="..\Shipped.Game\Shipped.Game.csproj" />
              </ItemGroup>
            </Project>
            """);
        workspace.Write("Sample/tools/build.ps1", "Write-Host build");

        var (succeeded, log) = Run("Shipped.Tests", "tools");

        Assert.True(succeeded, log.ToText());
        Assert.False(Directory.Exists(Output("MyTemplate.Tests")));
        Assert.False(Directory.Exists(Output("Shipped.Tests")));
        Assert.False(Directory.Exists(Output("tools")));
        Assert.True(File.Exists(Output("MyTemplate.Game/MyTemplate.Game.csproj")));
        Assert.DoesNotContain("Tests", File.ReadAllText(Output("MyTemplate.slnx")));
    }

    [Fact]
    public void TheNugetConfigsOfTheSampleAreNotStaged()
    {
        // The package leaves them out, so the content that the verify step builds has none either.
        Sample();
        workspace.Write("Sample/nuget.config", "<configuration />");
        workspace.Write("Sample/Shipped.Game/NuGet.Config", "<configuration />");

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        Assert.Empty(Directory.EnumerateFiles(workspace.FullPath("out"), "*", SearchOption.AllDirectories)
            .Where(file => string.Equals(Path.GetFileName(file), "nuget.config", StringComparison.OrdinalIgnoreCase)));
        Assert.True(File.Exists(Output("MyTemplate.Game/MyTemplate.Game.csproj")));
    }

    [Theory]
    [InlineData("Shipped.Game/Editor")]
    [InlineData("Shipped.Game\\Editor")]
    public void ANestedFolderCanBeExcluded(string folder)
    {
        Sample();
        workspace.Write("Sample/Shipped.Game/Editor/Tool.cs", "class Tool { }");
        workspace.Write("Sample/Shipped.Game/Game.cs", "class Game { }");

        var (succeeded, log) = Run(folder);

        Assert.True(succeeded, log.ToText());
        Assert.False(Directory.Exists(Output("MyTemplate.Game/Editor")));
        Assert.True(File.Exists(Output("MyTemplate.Game/Game.cs")));
        Assert.True(File.Exists(Output("MyTemplate.Game/MyTemplate.Game.csproj")));
    }

    [Fact]
    public void AnExcludedFolderThatIsNotThereIsAnError()
    {
        Sample();
        workspace.Write("Sample/Shipped.Tests/Shipped.Tests.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        var (succeeded, log) = Run("Shipped.Test");

        Assert.False(succeeded);
        Assert.Contains("Shipped.Test", Assert.Single(log.Messages, message => message.Type == LogMessageType.Error).Text);
    }

    [Fact]
    public void AnExcludedFolderInAnotherLetterCaseIsAnError()
    {
        Sample();
        workspace.Write("Sample/Shipped.Tests/Shipped.Tests.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        // A file system that ignores case (Windows, macOS) finds the folder; the error is then about the case.
        var (succeeded, log) = Run("shipped.tests");

        Assert.False(succeeded);
        Assert.Contains("shipped.tests", Assert.Single(log.Messages, message => message.Type == LogMessageType.Error).Text);
        Assert.False(Directory.Exists(Output("Shipped.Tests")));
    }

    [Fact]
    public void AnExcludedFolderOutsideTheSampleIsAnError()
    {
        Sample();
        workspace.Write("Other/File.txt", "outside");

        foreach (var folder in new[] { "../Other", workspace.FullPath("Sample/Shipped.Game") })
        {
            var (succeeded, log) = Run(folder);

            Assert.False(succeeded, folder);
            Assert.Contains(folder, Assert.Single(log.Messages, message => message.Type == LogMessageType.Error).Text);
        }
    }

    [Fact]
    public void AReferenceToAnExcludedProjectIsAnError()
    {
        Sample(gameProject: """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="..\tools\Shared\Shared.csproj" />
              </ItemGroup>
            </Project>
            """);
        workspace.Write("Sample/tools/Shared/Shared.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        var (succeeded, log) = Run("tools");

        Assert.False(succeeded);
        var error = Assert.Single(log.Messages, message => message.Type == LogMessageType.Error).Text;
        Assert.Contains("Shipped.Game.csproj", error);
        Assert.Contains("Shared.csproj", error);
    }

    [Fact]
    public void APackIgnoresNothingNew()
    {
        Pack();

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        Assert.True(File.Exists(Output("Assets/Rock.sdm3d")));
        Assert.True(File.Exists(Output("Assets/Raw/Rock.sdm3d")));
        Assert.True(File.Exists(Output("Resources/Rock.fbx")));
    }

    [Fact]
    public void APackLeavesOutAnExcludedFolder()
    {
        Pack();
        workspace.Write("Sample/tools/make.ps1", "Write-Host make");

        var (succeeded, log) = Run("Assets/Raw", "tools");

        Assert.True(succeeded, log.ToText());
        Assert.True(File.Exists(Output("Assets/Rock.sdm3d")));
        Assert.False(Directory.Exists(Output("Assets/Raw")));
        Assert.False(Directory.Exists(Output("tools")));
    }

    // A sample template with a game package and a Windows project.
    private void Sample(string gameProject = """<Project Sdk="Microsoft.NET.Sdk" />""")
    {
        workspace.Write("Sample/Shipped.sdtpl", """
            !TemplateSample
            Id: 0a1b2c3d-0000-4000-8000-000000000010
            Name: "Sample: Shipped"
            Scope: Session
            Group: Samples
            DefaultOutputName: Shipped
            """);
        workspace.Write("Sample/Shipped.Game/Shipped.Game.csproj", gameProject);
        workspace.Write("Sample/Shipped.Game/Shipped.Game.sdpkg", """
            !Package
            SerializedVersion: {Assets: 3.1.0.0}
            Meta:
                Name: Shipped.Game
                Version: 1.0.0
            """);
        workspace.Write("Sample/Shipped.Windows/Shipped.Windows.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="..\Shipped.Game\Shipped.Game.csproj" />
              </ItemGroup>
            </Project>
            """);
    }

    // An asset pack with a folder of raw files under its assets.
    private void Pack()
    {
        workspace.Write("Sample/Rocks.sdtpl", """
            !TemplateAssetPack
            Id: 0a1b2c3d-0000-4000-8000-000000000020
            Name: Rocks
            Scope: Package
            """);
        workspace.Write("Sample/Assets/Rock.sdm3d", "!Model\nId: 0a1b2c3d-0000-4000-8000-000000000021\n");
        workspace.Write("Sample/Assets/Raw/Rock.sdm3d", "!Model\nId: 0a1b2c3d-0000-4000-8000-000000000022\n");
        workspace.Write("Sample/Resources/Rock.fbx", "rock");
    }

    private (bool Succeeded, LoggerResult Log) Run(params string[] excludeFolders)
    {
        var log = new LoggerResult();
        var preprocessor = new TemplatePreprocessor { InputPath = workspace.FullPath("Sample"), OutputDirectory = workspace.FullPath("out"), SkipPrune = true };
        preprocessor.ExcludeFolders.AddRange(excludeFolders);
        return (preprocessor.Run(log), log);
    }

    private string Output(string path) => workspace.FullPath(Path.Combine("out", path));
}
