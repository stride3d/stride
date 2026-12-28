// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Stride.Tests;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Editor.Avalonia.ScreenshotTests;

/// <summary>
/// Runs each scenario in a Game Studio of its own (<see cref="Program"/>), and compares the pictures of the test with the baselines
/// in <c>baselines/&lt;first scenario&gt;</c>, taken on Windows for every system.
/// </summary>
public class EditorScreenshotTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(8);

    [Theory]
    [InlineData("StartWindow")]
    [InlineData("NewGame")]
    [InlineData("ScriptEditor")]
    [InlineData("EditScene")]
    [InlineData("TopDownCreate", "TopDownLoad")]
    [InlineData("RealWindow")]
    public void PicturesMatchTheBaselines(params string[] scenarios)
    {
        var root = FindRepositoryRoot();
        var testsDirectory = Path.Combine(root, "bin", "editor-tests", "avalonia");
        var runDirectory = Path.Combine(testsDirectory, scenarios[0]);
        if (Directory.Exists(runDirectory))
            Directory.Delete(runDirectory, recursive: true);
        Directory.CreateDirectory(runDirectory);
        // The games restore Stride from bin/packages, as the samples of the repository do
        File.Copy(Path.Combine(root, "samples", "nuget.config"), Path.Combine(testsDirectory, "nuget.config"), overwrite: true);

        foreach (var scenario in scenarios)
        {
            var start = new ProcessStartInfo("dotnet") { WorkingDirectory = root, ArgumentList = { typeof(Program).Assembly.Location, scenario, runDirectory } };
            // The same renderer everywhere: WARP on Windows, Lavapipe on Linux (VK_DRIVER_FILES). macOS has none: its GPU draws.
            // In a real window on Windows, the game must use the GPU of the window to share its frames with it.
            if (!OperatingSystem.IsMacOS() && !(OperatingSystem.IsWindows() && scenario == nameof(Scenarios.RealWindow)))
                start.Environment["STRIDE_GRAPHICS_SOFTWARE_RENDERING"] = "1";
            using var editor = RedirectedProcess.Start(start, output.WriteLine, output.WriteLine);
            if (!editor.WaitForExit(Timeout, output.WriteLine))
            {
                editor.Process.Kill(entireProcessTree: true);
                Assert.Fail($"{scenario}: Game Studio still runs after {Timeout.TotalMinutes} minutes.");
            }
            Assert.True(editor.Process.ExitCode == 0, $"{scenario}: Game Studio exited with {editor.Process.ExitCode}: see the output of the test, and the pictures of its windows in {runDirectory}.");
        }

        var pictures = PicturesIn(Path.Combine(runDirectory, "screenshots"));
        var baselines = PicturesIn(Path.Combine(root, "tests", "editor", "Stride.Editor.Avalonia.ScreenshotTests", "baselines", scenarios[0]));
        var failures = new List<string>();
        foreach (var name in pictures.Keys.Union(baselines.Keys))
        {
            if (!pictures.TryGetValue(name, out var picture))
                failures.Add($"{name}: the scenario took no such picture");
            else if (!baselines.TryGetValue(name, out var baseline))
                failures.Add($"{name}: no baseline; the picture is {picture}");
            else
            {
                var difference = Picture.Load(picture).CompareTo(Picture.Load(baseline));
                output.WriteLine($"{name}: {difference}");
                if (!difference.IsMatch)
                    failures.Add($"{name}: {difference}; the picture is {picture}");
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static Dictionary<string, string> PicturesIn(string directory)
        => Directory.Exists(directory) ? Directory.GetFiles(directory, "*.png").ToDictionary(x => Path.GetFileNameWithoutExtension(x)) : [];

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Stride.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException($"{AppContext.BaseDirectory} is not in a checkout of Stride.");
    }
}
