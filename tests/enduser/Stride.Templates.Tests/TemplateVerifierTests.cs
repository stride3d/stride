// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.TemplateGenerator;
using Xunit;

namespace Stride.Templates.Tests;

/// <summary>
/// The verify step: a project made from a template, in a folder that nothing above configures, and built. The templates
/// here are written by hand and reference no Stride package, so they build anywhere.
/// </summary>
public sealed class TemplateVerifierTests : IDisposable
{
    private readonly TemplateWorkspace workspace = new();

    public void Dispose() => workspace.Dispose();

    [Fact]
    public void ATemplateThatBuildsPasses()
    {
        var shortName = Template(gameProject: Library());

        var (succeeded, log) = Run(shortName);

        Assert.True(succeeded, log.ToText());
        Assert.False(Directory.Exists(workspace.FullPath("work")));
        Assert.Contains(log.Messages, message => message.Text.Contains("TemplateCheck.Game", StringComparison.Ordinal));
    }

    [Fact]
    public void ATemplateThatNeedsAFileAboveFails()
    {
        var shortName = Template(gameProject: """<Project Sdk="Microsoft.NET.Sdk" />""");
        // As a sample that gets its target framework from its repository
        workspace.Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        var (succeeded, log) = Run(shortName);

        Assert.False(succeeded);
        Assert.Contains(log.Messages, message => message.Type == LogMessageType.Error && message.Text.Contains(workspace.FullPath("work"), StringComparison.Ordinal));
        Assert.True(Directory.Exists(workspace.FullPath("work/TemplateCheck")));
    }

    [Fact]
    public void APackIsSkipped()
    {
        workspace.Write("content/.template.config/template.json", """
            {
              "$schema": "http://json.schemastore.org/template",
              "author": "Test",
              "identity": "Test.Pack",
              "name": "Pack",
              "shortName": "test-pack",
              "tags": { "type": "item" },
            }
            """);
        workspace.Write("content/Assets/Rock.sdm3d", "!Model");

        var (succeeded, log) = Run("test-pack");

        Assert.True(succeeded, log.ToText());
        Assert.False(Directory.Exists(workspace.FullPath("work/hive")));
    }

    [Fact]
    public void TheProjectOfThisMachinesPlatformIsBuiltAfterTheLibrary()
    {
        var shortName = Template(gameProject: Library());
        var host = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
        foreach (var platform in new[] { "Windows", "Linux", "macOS", "Android" })
        {
            workspace.Write($"content/MyTemplate.{platform}/MyTemplate.{platform}.csproj", platform == host
                ? Library()
                : "<Project Sdk=\"Microsoft.NET.Sdk\"><Target Name=\"Build\"><Error Text=\"not here\" /></Target></Project>");
        }

        var (succeeded, log) = Run(shortName);

        Assert.True(succeeded, log.ToText());
        Assert.Contains(log.Messages, message => message.Text.Contains($"built TemplateCheck.Game, TemplateCheck.{host}", StringComparison.Ordinal));
    }

    [Fact]
    public void TheProjectOfThisMachinesPlatformIsAskedFor()
    {
        // The platforms choice of a Stride template, whose own detection of the host can be wrong (on macOS, OSTYPE is
        // not exported): here its default names no desktop platform
        var shortName = Template(gameProject: Library(), symbols: """
            "symbols": {
              "platforms": {
                "type": "parameter",
                "datatype": "choice",
                "allowMultipleValues": true,
                "enableQuotelessLiterals": true,
                "defaultValue": "android",
                "choices": [ { "choice": "windows" }, { "choice": "linux" }, { "choice": "macos" }, { "choice": "android" } ]
              }
            },
            "sources": [
              {
                "modifiers": [
                  { "condition": "(!(platforms == \"windows\"))", "exclude": [ "MyTemplate.Windows/**" ] },
                  { "condition": "(!(platforms == \"linux\"))", "exclude": [ "MyTemplate.Linux/**" ] },
                  { "condition": "(!(platforms == \"macos\"))", "exclude": [ "MyTemplate.macOS/**" ] }
                ]
              }
            ],
            """);
        foreach (var platform in new[] { "Windows", "Linux", "macOS" })
            workspace.Write($"content/MyTemplate.{platform}/MyTemplate.{platform}.csproj", Library());
        var host = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";

        var (succeeded, log) = Run(shortName);

        Assert.True(succeeded, log.ToText());
        Assert.Contains(log.Messages, message => message.Text.EndsWith($"built TemplateCheck.Game, TemplateCheck.{host}", StringComparison.Ordinal));
    }

    [Fact]
    public void ALeftoverWorkFolderIsEmptiedFirst()
    {
        var shortName = Template(gameProject: Library());
        workspace.Write("work/TemplateCheck/Broken/Broken.csproj", "not a project");
        workspace.Write("work/stale.txt", "left over");
        workspace.Write("work/.stride-template-verify", "");

        var (succeeded, log) = Run(shortName);

        Assert.True(succeeded, log.ToText());
        Assert.False(Directory.Exists(workspace.FullPath("work")));
    }

    [Fact]
    public void AFolderThatTheVerifierDidNotMakeIsLeftAsItIs()
    {
        var shortName = Template(gameProject: Library());
        workspace.Write("work/mine.txt", "not the verifier's");

        var (succeeded, log) = Run(shortName);

        Assert.False(succeeded);
        Assert.Contains("did not make", Assert.Single(log.Messages, message => message.Type == LogMessageType.Error).Text);
        Assert.True(File.Exists(workspace.FullPath("work/mine.txt")));
    }

    private static string Library() => """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    // A project template in content/, with a game library: its short name is unique, as dotnet new may keep a template cache.
    private string Template(string gameProject, string symbols = "")
    {
        var shortName = $"test-check-{Guid.NewGuid():N}";
        workspace.Write("content/.template.config/template.json", $$"""
            {
              "$schema": "http://json.schemastore.org/template",
              "author": "Test",
              "identity": "Test.{{shortName}}",
              "name": "Check",
              "shortName": "{{shortName}}",
              "sourceName": "MyTemplate",
              "preferNameDirectory": true,
              {{symbols}}
              "tags": { "language": "C#", "type": "project" }
            }
            """);
        workspace.Write("content/MyTemplate.Game/MyTemplate.Game.csproj", gameProject);
        workspace.Write("content/MyTemplate.Game/Game.cs", "namespace MyTemplate; public sealed class Game { }");
        return shortName;
    }

    private (bool Succeeded, LoggerResult Log) Run(string shortName)
    {
        var log = new LoggerResult();
        var verifier = new TemplateVerifier { ContentPath = workspace.FullPath("content"), ShortName = shortName, WorkPath = workspace.FullPath("work") };
        return (verifier.Run(log), log);
    }
}
