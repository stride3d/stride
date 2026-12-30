// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

// Replaces the baselines of the Game Studio screenshot tests (WPF and Avalonia) that didn't match in a run by the pictures of that run.
// Usage: dotnet run --file tests/editor/update-baselines.cs -- [<number or address of a CI run>]
// Without a run, it takes the pictures of the last local runs.

using System.Diagnostics;

const string WpfArtifact = "screenshots-editor-Direct3D11", AvaloniaArtifact = "editor-avalonia-pictures-Windows-Direct3D11";

var tests = (string)AppContext.GetData("EntryPointFileDirectoryPath")!;
if (args.Length == 0)
{
    var root = Path.Combine(tests, "..", "..");
    return Update(root, Path.Combine(root, "bin", "editor-tests", "avalonia"));
}

// https://github.com/<owner>/<repository>/actions/runs/<number>, and maybe more, or the number alone
var address = args[0].Split('/');
var isAddress = address is ["https:", "", "github.com", _, _, "actions", "runs", _, ..];
var repository = isAddress ? $"{address[3]}/{address[4]}" : "stride3d/stride";
if (args.Length > 1 || !long.TryParse(isAddress ? address[7] : args[0], out var run))
{
    Console.Error.WriteLine("usage: update-baselines.cs [<number or address of a CI run>]");
    return 2;
}

var download = Directory.CreateTempSubdirectory("stride-baselines-");
try
{
    // Each artifact that the run has goes to a folder of its name
    using var gh = Process.Start("gh", ["run", "download", $"{run}", "--repo", repository, "--name", WpfArtifact, "--name", AvaloniaArtifact, "--dir", download.FullName]);
    gh.WaitForExit();
    return gh.ExitCode != 0 ? 1 : Update(Path.Combine(download.FullName, WpfArtifact), Path.Combine(download.FullName, AvaloniaArtifact));
}
finally
{
    download.Delete(recursive: true);
}

int Update(string wpf, string avalonia)
{
    var count = Copy(avalonia, Path.Combine("Stride.Editor.Avalonia.ScreenshotTests", "baselines"));
    // One set of pictures per display scale
    foreach (var pictures in Directory.Exists(wpf) ? Directory.GetDirectories(wpf, "ui-test-out-dpi*") : [])
        count += Copy(pictures, Path.Combine("Stride.Editor.Wpf.Tests", "baselines", Path.GetFileName(pictures)["ui-test-out-".Length..]));
    Console.WriteLine(count == 0 ? "No new picture: every baseline matched, or the tests stopped before they compared them." : $"{count} baselines updated: look at each of them before you commit it.");
    return 0;
}

// The tests put the pictures that didn't match in <scenario>/new-baselines
int Copy(string pictures, string baselines)
{
    var count = 0;
    foreach (var scenario in Directory.Exists(pictures) ? Directory.GetDirectories(pictures) : [])
    {
        var source = Path.Combine(scenario, "new-baselines");
        foreach (var picture in Directory.Exists(source) ? Directory.GetFiles(source, "*.png") : [])
        {
            var name = Path.Combine(baselines, Path.GetFileName(scenario), Path.GetFileName(picture));
            var baseline = Path.Combine(tests, name);
            Console.WriteLine($"{(File.Exists(baseline) ? "replaced" : "added")} {name}");
            Directory.CreateDirectory(Path.GetDirectoryName(baseline)!);
            File.Copy(picture, baseline, overwrite: true);
            count++;
        }
    }
    return count;
}
