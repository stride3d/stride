// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

namespace Stride.Launcher.Tests;

public sealed class GameStudioSessionTests : IDisposable
{
    // Named shared memory exists on Windows only. A path of its own per test: the blocks are seen by every process of the logon session.
    private readonly string solution = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "MyGame.sln");

    public void Dispose() => GameStudioSession.Withdraw();

    [Fact]
    public void AnnouncedSolutionGivesThisProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Assert.True(GameStudioSession.Announce(solution));

        Assert.Equal(Environment.ProcessId, GameStudioSession.FindProcessId(solution));
    }

    [Fact]
    public void SolutionIsFoundWhateverTheCaseAndSeparators()
    {
        if (!OperatingSystem.IsWindows())
            return;

        GameStudioSession.Announce(solution);

        Assert.Equal(Environment.ProcessId, GameStudioSession.FindProcessId(solution.ToLowerInvariant().Replace('\\', '/')));
    }

    [Fact]
    public void OtherSolutionIsNotFound()
    {
        if (!OperatingSystem.IsWindows())
            return;

        GameStudioSession.Announce(solution);

        Assert.Null(GameStudioSession.FindProcessId(Path.ChangeExtension(solution, ".slnx")));
    }

    [Fact]
    public void WithdrawnSolutionIsGone()
    {
        if (!OperatingSystem.IsWindows())
            return;

        GameStudioSession.Announce(solution);
        GameStudioSession.Withdraw();

        Assert.Null(GameStudioSession.FindProcessId(solution));
    }

    [Fact]
    public void SameSolutionAnnouncedAgainStaysAnnounced()
    {
        if (!OperatingSystem.IsWindows())
            return;

        GameStudioSession.Announce(solution);

        Assert.True(GameStudioSession.Announce(solution.ToUpperInvariant()));
        Assert.Equal(Environment.ProcessId, GameStudioSession.FindProcessId(solution));
    }

    [Fact]
    public void AnotherSolutionReplacesTheFirst()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var other = Path.ChangeExtension(solution, ".slnx");
        GameStudioSession.Announce(solution);

        Assert.True(GameStudioSession.Announce(other));
        Assert.Null(GameStudioSession.FindProcessId(solution));
        Assert.Equal(Environment.ProcessId, GameStudioSession.FindProcessId(other));
    }
}
