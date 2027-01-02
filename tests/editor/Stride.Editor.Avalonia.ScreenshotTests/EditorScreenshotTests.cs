// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Stride.GameStudio.Avalonia.Helpers;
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
    [InlineData("EditScene", "RunGame")]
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
        if (scenarios.Contains(nameof(Scenarios.RunGame)))
            AddGamePicture(root, runDirectory);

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
        var newBaselines = Directory.CreateDirectory(Path.Combine(runDirectory, "new-baselines")).FullName;
        var failures = new List<string>();
        void Fail(string name, string reason, string picture)
        {
            // For update-baselines.cs
            File.Copy(picture, Path.Combine(newBaselines, name + ".png"));
            failures.Add($"{name}: {reason}; the picture is {picture}");
        }
        foreach (var name in pictures.Keys.Union(baselines.Keys))
        {
            if (!pictures.TryGetValue(name, out var picture))
                failures.Add($"{name}: the scenario took no such picture");
            else if (!baselines.TryGetValue(name, out var baseline))
                Fail(name, "no baseline", picture);
            else
            {
                var difference = Picture.Load(picture).CompareTo(Picture.Load(baseline));
                output.WriteLine($"{name}: {difference}");
                if (!difference.IsMatch)
                    Fail(name, difference.Description, picture);
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// Makes the games of a run take a picture of themselves: MSBuild reads the files above them.
    /// </summary>
    private static void AddGamePicture(string root, string runDirectory)
    {
        const string targets = "Directory.Build.targets", picture = "GamePicture.cs", warp = "d3d10warp.dll";
        var source = Path.Combine(root, "tests", "editor", "Stride.Editor.Avalonia.ScreenshotTests", "Game");
        File.WriteAllText(Path.Combine(runDirectory, targets), File.ReadAllText(Path.Combine(source, targets)).Replace("$STRIDE_VERSION$", StrideGameStudio.EditorVersion));
        File.Copy(Path.Combine(source, picture), Path.Combine(runDirectory, picture));
        if (OperatingSystem.IsWindows())
            File.Copy(Path.Combine(AppContext.BaseDirectory, warp), Path.Combine(runDirectory, warp));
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
