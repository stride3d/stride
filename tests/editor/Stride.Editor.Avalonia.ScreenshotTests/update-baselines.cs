// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

// Replaces the baselines that didn't match in a run of the tests by the pictures of that run.
// Usage: dotnet run --file tests/editor/Stride.Editor.Avalonia.ScreenshotTests/update-baselines.cs -- [<number or address of a CI run>]
// Without a run, it takes the pictures of the last local run.

using System.Diagnostics;

const string Artifact = "editor-avalonia-pictures-Windows-Direct3D11";

var project = (string)AppContext.GetData("EntryPointFileDirectoryPath")!;
if (args.Length == 0)
    return Update(Path.Combine(project, "..", "..", "..", "bin", "editor-tests", "avalonia"));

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
    using var gh = Process.Start("gh", ["run", "download", $"{run}", "--repo", repository, "--name", Artifact, "--dir", download.FullName]);
    gh.WaitForExit();
    return gh.ExitCode != 0 ? 1 : Update(download.FullName);
}
finally
{
    download.Delete(recursive: true);
}

// The tests put the pictures that didn't match in <first scenario>/new-baselines
int Update(string pictures)
{
    var count = 0;
    foreach (var scenario in Directory.Exists(pictures) ? Directory.GetDirectories(pictures) : [])
    {
        var source = Path.Combine(scenario, "new-baselines");
        foreach (var picture in Directory.Exists(source) ? Directory.GetFiles(source, "*.png") : [])
        {
            var name = Path.Combine(Path.GetFileName(scenario), Path.GetFileName(picture));
            var baseline = Path.Combine(project, "baselines", name);
            Console.WriteLine($"{(File.Exists(baseline) ? "replaced" : "added")} {name}");
            Directory.CreateDirectory(Path.GetDirectoryName(baseline)!);
            File.Copy(picture, baseline, overwrite: true);
            count++;
        }
    }
    Console.WriteLine(count == 0 ? "No new picture: every baseline matched, or the tests stopped before they compared them." : $"{count} baselines updated: look at each of them before you commit it.");
    return 0;
}
