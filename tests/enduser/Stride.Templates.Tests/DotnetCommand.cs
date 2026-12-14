// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Text;
using Stride.Tests;
using Xunit.Abstractions;

namespace Stride.Templates.Tests;

/// <summary>
/// Runs the <c>dotnet</c> command line for a test, and writes what it printed to the test's output.
/// </summary>
public static class DotnetCommand
{
    /// <summary>Runs <c>dotnet</c> with these arguments and waits for it to end.</summary>
    /// <returns>The exit code, and the standard output followed by the error output.</returns>
    public static (int ExitCode, string Output) Run(ITestOutputHelper output, string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = workingDir };
        // No node kept for reuse and no MSBuild server: they would outlive the test, with the DLLs they loaded locked
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var proc = RedirectedProcess.Start(psi, line => stdout.AppendLine(line), line => stderr.AppendLine(line));
        proc.WaitForExit(Timeout.InfiniteTimeSpan, output.WriteLine);
        var combined = (stdout.ToString() + stderr).Trim();
        output.WriteLine($"$ dotnet {string.Join(' ', args)}");
        output.WriteLine($"  → exit {proc.Process.ExitCode}");
        if (combined.Length > 0)
            output.WriteLine(combined);
        return (proc.Process.ExitCode, combined);
    }

    /// <summary>
    /// Walks up from the test's bin folder to the root of the repository, the folder of <c>Stride.slnx</c>.
    /// </summary>
    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Stride.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repo root (no Stride.slnx found walking up from test bin dir)");
    }
}
