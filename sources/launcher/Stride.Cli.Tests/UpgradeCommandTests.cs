// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.CommandLine;
using Stride.Cli.Core;
using Xunit;

namespace Stride.Cli.Tests;

// Runs 'stride upgrade' on a solution whose project doesn't reference Stride. Every case ends before an Asset Compiler runs.
[Collection(CommandRunCollection.Name)]
public sealed class UpgradeCommandTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Stride.Cli.Tests", Guid.NewGuid().ToString("N"));
    private readonly string solution;

    public UpgradeCommandTests()
    {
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
    }

    [Fact]
    public void RevertTakesNoVersion()
    {
        var (exitCode, _, error) = RunUpgrade(solution, "--revert", "--version", "4.5.0");

        Assert.Equal(1, exitCode);
        Assert.Contains("--revert puts back the files of the last upgrade", error);
    }

    [Fact]
    public void TheOptionsItDoesNotKnowAreLeftToTheAssetCompiler()
    {
        // Not a parse error: the command runs, and stops on the project, which has no Stride version to revert
        var (exitCode, _, error) = RunUpgrade(solution, "--revert", "--keep-partial", "--some-later-option");

        Assert.Equal(1, exitCode);
        Assert.Contains("Could not determine the Stride version of the project", error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePathIsTheFirstTokenThatIsNotAnOption(bool withPath)
    {
        // Before the path, or without one, an option passed on isn't taken for the path
        var (exitCode, _, error) = withPath
            ? RunUpgrade("--keep-partial", solution, "--revert")
            : RunUpgrade("--keep-partial", "--revert");

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("does not exist", error);
        Assert.Contains(withPath ? "Could not determine the Stride version of the project" : "No solution or project found in the current directory", error);
    }

    [Fact]
    public void TheValueOfAnOptionPassedOnIsNotThePath()
    {
        IReadOnlyList<UpgradeOption> options = [UpgradeOption.FromPrototype("report="), UpgradeOption.FromPrototype("keep-partial")];

        var (path, passedOn) = UpgradeCommand.SplitPath(["--report", "out.md", "Game.slnx", "--keep-partial"], options);

        Assert.Equal("Game.slnx", path);
        Assert.Equal(["--report", "out.md", "--keep-partial"], passedOn);
    }

    [Fact]
    public void WithoutTheOptionsOfTheCompilerAValueIsAfterEqualsOnly()
    {
        Assert.Equal("out.md", UpgradeCommand.SplitPath(["--report", "out.md"], options: null).Path);
        Assert.Null(UpgradeCommand.SplitPath(["--report=out.md"], options: null).Path);
    }

    [Theory]
    [InlineData("v|verbose", new[] { "-v", "--verbose" }, false)]
    [InlineData("report=", new[] { "--report" }, true)]
    [InlineData("property:", new[] { "--property" }, false)]
    public void APrototypeGivesTheNamesAsTyped(string prototype, string[] names, bool takesValue)
    {
        var option = UpgradeOption.FromPrototype(prototype);

        Assert.Equal(names, option.Names);
        Assert.Equal(takesValue, option.TakesValue);
    }

    [Theory]
    // References raised by hand above the target, with a record below them: the way back to the target
    [InlineData("4.4.3", "its Stride upgrade record says 4.4.3: no upgrade ran past 4.4.3. To use 4.5.9, run 'stride upgrade --version 4.5.9'. To stay on 4.5.8, put its Stride package references back to 4.5.8 or lower, then run 'stride upgrade' again.")]
    [InlineData("4.5.9", "Project is already on Stride 4.5.9; nothing to upgrade (requested 4.5.8).")]
    [InlineData(null, "Project is already on Stride 4.5.9; nothing to upgrade (requested 4.5.8).")]
    public void AProjectAboveTheTargetIsLeftAsItIs(string? record, string expected)
    {
        var message = UpgradeCommand.AlreadyOn(new Stride.Core.PackageVersion("4.5.9"), new Stride.Core.PackageVersion("4.5.8"), record is not null ? new Stride.Core.PackageVersion(record) : null);

        Assert.EndsWith(expected, message);
    }

    [Fact]
    public void TheOldestUpgradeRecordOfTheProjectsIsRead()
    {
        var gameFolder = Path.GetDirectoryName(solution)!;
        Assert.Null(StrideVersionManager.FindOldestUpgradeRecord(gameFolder));

        File.WriteAllText(Path.Combine(gameFolder, "Game.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <StrideUpgradeRecord Include="MyPlugin" Version="1.0.0" />
                <StrideUpgradeRecord Include="Stride" Version="4.5.4" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(gameFolder, "Game.Windows.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <StrideUpgradeRecord Include="Stride" Version="4.5.2-beta" />
              </ItemGroup>
            </Project>
            """);

        Assert.Equal("4.5.2-beta", StrideVersionManager.FindOldestUpgradeRecord(gameFolder)?.ToString());
    }

    [Fact]
    public void HelpNamesTheAssetCompilerItsOptionsComeFrom()
    {
        var (exitCode, output, _) = RunUpgrade("--help", "--version", "9.9.9");

        Assert.Equal(0, exitCode);
        Assert.Contains("--revert", output);
        Assert.Contains("Install Stride 9.9.9 to list the options of its Asset Compiler.", output);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private (int ExitCode, string Output, string Error) RunUpgrade(params string[] arguments)
    {
        var command = new RootCommand();
        command.Subcommands.Add(UpgradeCommand.Create(new StrideVersionManager()));
        foreach (var option in command.Options)
            if (option is System.CommandLine.Help.HelpOption helpOption)
                helpOption.Action = new CliHelpAction();

        var previousDirectory = Environment.CurrentDirectory;
        var previousOutput = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Environment.CurrentDirectory = root;
            Console.SetOut(output);
            Console.SetError(error);
            var exitCode = command.Parse(["upgrade", .. arguments]).Invoke(new InvocationConfiguration { Output = output, Error = error });
            return (exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
            Environment.CurrentDirectory = previousDirectory;
        }
    }
}
