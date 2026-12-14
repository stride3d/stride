// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

namespace Stride.Cli.Tests;

public sealed class UpgradeFailureQuestionTests
{
    [Fact]
    public void TheQuestionGivesBackItsProjectsAndSteps()
    {
        var line = UpgradeFailureQuestion.Write(
        [
            new("Game", [new("Failed", "Stride-4.5.0-P2", "Add the plugin packages", null), new("NotRun", "Stride-4.5.5-P1", "Change the runtime", null)]),
            new("Game.Windows", [UpgradeFailureQuestion.Stopped("the project it references, Game, could not be upgraded.")]),
        ]);

        var projects = UpgradeFailureQuestion.TryRead(line);

        Assert.NotNull(projects);
        Assert.Equal(["Game", "Game.Windows"], projects.Select(project => project.Name));
        Assert.Equal(new UpgradeFailureQuestion.Step("NotRun", "Stride-4.5.5-P1", "Change the runtime", null), projects[0].StepsLeft[1]);
        Assert.Equal(UpgradeFailureQuestion.Stopped("the project it references, Game, could not be upgraded."), projects[1].StepsLeft[0]);
    }

    [Theory]
    [InlineData("info: 10.252s   failed   Stride-4.5.0-P2 Add the plugin packages")]
    [InlineData("stride-upgrade-failed: not json")]
    public void AnyOtherLineIsNoQuestion(string line)
        => Assert.Null(UpgradeFailureQuestion.TryRead(line));

    [Fact]
    public void TheOptionGoesOnlyToAnAssetCompilerThatHasIt()
    {
        UpgradeOption[] withIt = [new(["--keep-partial"], false), new([UpgradeFailureQuestion.Option], false)];
        UpgradeOption[] without = [new(["--keep-partial"], false)];

        Assert.True(UpgradeCommand.Asks(UpgradeFailureQuestion.Option, asked: true, withIt));
        Assert.False(UpgradeCommand.Asks(UpgradeFailureQuestion.Option, asked: false, withIt));
        Assert.False(UpgradeCommand.Asks(UpgradeFailureQuestion.Option, asked: true, without));
        Assert.False(UpgradeCommand.Asks(CodeStepsQuestion.Option, asked: true, withIt));
        // A 4.5 Asset Compiler from before 'list-options', or a revert, which reads no options
        Assert.False(UpgradeCommand.Asks(UpgradeFailureQuestion.Option, asked: true, null));
    }

    [Fact]
    public void TheCodeStepsQuestionGivesBackItsProjects()
    {
        var line = CodeStepsQuestion.Write([new("Game", "it isn't restored, so its code steps can't run")]);

        Assert.Equal([new CodeStepsQuestion.Project("Game", "it isn't restored, so its code steps can't run")], CodeStepsQuestion.TryRead(line));
        Assert.Null(UpgradeFailureQuestion.TryRead(line));
        Assert.Null(CodeStepsQuestion.TryRead(UpgradeFailureQuestion.Write([])));
    }
}
