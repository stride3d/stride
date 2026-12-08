// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Stride.Core.Assets;
using Stride.Launcher.Services;
using Xunit;

namespace Stride.Launcher.Tests;

public sealed class UninstallTests
{
    [Theory]
    [InlineData(new[] { "/uninstall" }, false)]
    [InlineData(new[] { "/uninstall", "/quiet" }, true)]
    [InlineData(new[] { "/Quiet", "/Uninstall" }, true)]
    public void ProcessArguments_ReadsUninstallAndQuiet(string[] args, bool quiet)
    {
        var arguments = Launcher.ProcessArguments(args);

        Assert.Equal([LauncherArguments.ActionType.Uninstall], arguments.Actions);
        Assert.Equal(quiet, arguments.Quiet);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    // No desktop (SYSTEM, session 0): a dialog would be invisible and block the setup
    [InlineData(false, false, true)]
    public void IsQuietUninstall(bool quiet, bool userInteractive, bool expected)
    {
        Assert.Equal(expected, Launcher.IsQuietUninstall(quiet, userInteractive));
    }

    // GameStudio 4.4 and 4.3 share Core, a local build uses its own dev packages and one 4.4 tool
    private static readonly Dictionary<string, string[]> Graph = new()
    {
        ["GameStudio/4.4"] = ["Engine/4.4", "Tool/4.4"],
        ["Engine/4.4"] = ["Core/shared"],
        ["GameStudio/4.3"] = ["Engine/4.3"],
        ["Engine/4.3"] = ["Core/shared"],
        ["GameStudio/dev"] = ["Engine/dev", "Tool/4.4"],
        ["Engine/dev"] = [],
    };

    private static IEnumerable<string> Dependencies(string package) => Graph.GetValueOrDefault(package, []);

    [Fact]
    public void FindRemovable_RemovesReleasesThenTheirPackages()
    {
        var removable = StridePackageReferences.FindRemovable(["GameStudio/4.4", "GameStudio/4.3"], [], Dependencies, StringComparer.Ordinal);

        Assert.Equal(["GameStudio/4.4", "GameStudio/4.3"], removable.Take(2));
        Assert.Equal(["Core/shared", "Engine/4.3", "Engine/4.4", "Tool/4.4"], removable.Skip(2).Order());
    }

    [Fact]
    public void FindRemovable_KeepsLocalBuildsAndWhatTheyUse()
    {
        var removable = StridePackageReferences.FindRemovable(["GameStudio/4.4"], ["GameStudio/dev"], Dependencies, StringComparer.Ordinal);

        Assert.Equal(["Core/shared", "Engine/4.4", "GameStudio/4.4"], removable.Order());
    }

    [Fact]
    public void Find_ExcludesMainPackages()
    {
        var referenced = StridePackageReferences.Find(["GameStudio/4.3"], Dependencies, StringComparer.Ordinal);

        Assert.Equal(["Core/shared", "Engine/4.3"], referenced.Order());
    }

    [Fact]
    public void FindUnused_KeepsThePackagesOfALocalBuildThatIsStillThere()
    {
        // GameStudio/dev's packages look unused while its checkout invalidated them in the NuGet cache
        var previous = StridePackageReferences.Find(["GameStudio/4.4", "GameStudio/dev"], Dependencies, StringComparer.Ordinal);
        var current = StridePackageReferences.Find(["GameStudio/4.3"], Dependencies, StringComparer.Ordinal);

        var unused = StridePackageReferences.FindUnused(previous, current, package => package.EndsWith("/dev", StringComparison.Ordinal));

        Assert.Equal(["Engine/4.4", "Tool/4.4"], unused.Order());
    }

    [Fact]
    public void FindUnused_RemovesThePackagesOfADeletedLocalBuild()
    {
        var previous = StridePackageReferences.Find(["GameStudio/4.4", "GameStudio/dev"], Dependencies, StringComparer.Ordinal);
        var current = StridePackageReferences.Find(["GameStudio/4.4"], Dependencies, StringComparer.Ordinal);

        var unused = StridePackageReferences.FindUnused(previous, current, _ => false);

        Assert.Equal(["Engine/dev"], unused);
    }

    [Theory]
    [InlineData(0L, "1 MB")]
    [InlineData(300L << 20, "300 MB")]
    [InlineData(3L << 30, "3 GB")]
    public void FormatSize(long bytes, string expected)
    {
        Assert.Equal(expected, Launcher.FormatSize(bytes));
    }

    [Theory]
    [InlineData(true, 0L, false)]
    [InlineData(true, 0x1234L, true)]
    // macOS and Linux: no window handle, as for the launcher open from its bundle
    [InlineData(false, 0L, true)]
    public void IsAskedToClose(bool onWindows, long mainWindowHandle, bool expected)
    {
        Assert.Equal(expected, UninstallHelper.IsAskedToClose(onWindows, new IntPtr(mainWindowHandle)));
    }

    [Fact]
    public void EndProcessesInPaths_EndsWhatRunsFromThePath()
    {
        // A copy of a system program, so that its folder holds nothing else that runs
        var folder = Path.Combine(Path.GetTempPath(), $"stride-uninstall-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var (source, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 60 127.0.0.1")
            : ("/bin/sleep", "60");
        var executable = Path.Combine(folder, Path.GetFileName(source));
        File.Copy(source, executable);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(executable, File.GetUnixFileMode(source));
        using var process = Process.Start(new ProcessStartInfo(executable, arguments) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var log = new List<string>();
            Assert.Equal(0, UninstallHelper.EndProcessesInPaths([folder], TimeSpan.FromSeconds(1), log.Add));
            Assert.True(process.HasExited);
            Assert.Contains(log, line => line.Contains(process.Id.ToString(), StringComparison.Ordinal));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            process.WaitForExit();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void HostInstanceMutex_IsHeldWhileAnEditorHoldsIt()
    {
        var appDirectory = Path.Combine(Path.GetTempPath(), $"stride-host-{Guid.NewGuid():N}", "lib", "net10.0");

        Assert.False(HostInstanceMutex.IsHeld(appDirectory));
        using (HostInstanceMutex.Hold(appDirectory))
            Assert.True(HostInstanceMutex.IsHeld(appDirectory + Path.DirectorySeparatorChar));
        Assert.False(HostInstanceMutex.IsHeld(appDirectory));
    }
}
