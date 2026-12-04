// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.CommandLine;
using Stride.Cli.Core;
using Xunit;

namespace Stride.Cli.Tests;

// Runs 'stride studio <solution>' from a folder with no project. Both cases fail before anything is started.
[Collection(CommandRunCollection.Name)]
public sealed class StudioCommandTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Stride.Cli.Tests", Guid.NewGuid().ToString("N"));
    private readonly string solution;
    private readonly string otherFolder;

    public StudioCommandTests()
    {
        // A solution whose project does not reference Stride: its restore gives no Stride version.
        var gameFolder = Directory.CreateDirectory(Path.Combine(root, "Game")).FullName;
        File.WriteAllText(Path.Combine(gameFolder, "Game.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        solution = Path.Combine(gameFolder, "Game.slnx");
        File.WriteAllText(solution, """
            <Solution>
              <Project Path="Game.csproj" />
            </Solution>
            """);
        otherFolder = Directory.CreateDirectory(Path.Combine(root, "Other")).FullName;
    }

    [Fact]
    public void TheVersionComesFromTheProjectsOfTheSolution()
    {
        var (exitCode, error) = RunStudio(solution);

        Assert.Equal(1, exitCode);
        Assert.Contains($"Could not determine the Stride version for the project in '{solution}'", error);
    }

    [Fact]
    public void VersionWinsOverTheSolution()
    {
        var (exitCode, error) = RunStudio(solution, "--version", "9.9.9");

        Assert.Equal(1, exitCode);
        Assert.Contains("Game Studio for Stride 9.9.9", error);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private (int ExitCode, string Error) RunStudio(params string[] arguments)
    {
        var command = new RootCommand();
        command.Subcommands.Add(ToolCommands.CreateStudio(new StrideVersionManager()));

        var previousDirectory = Environment.CurrentDirectory;
        var previousError = Console.Error;
        using var error = new StringWriter();
        try
        {
            Environment.CurrentDirectory = otherFolder;
            Console.SetError(error);
            var exitCode = command.Parse(["studio", .. arguments]).Invoke();
            return (exitCode, error.ToString());
        }
        finally
        {
            Console.SetError(previousError);
            Environment.CurrentDirectory = previousDirectory;
        }
    }
}
