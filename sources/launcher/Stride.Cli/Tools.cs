// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.ComponentModel;
using System.Diagnostics;
using Stride;
using Stride.Core.Assets;

internal static class Tools
{
    // Runs a located tool, forwarding arguments. When wait is true (Asset Compiler) the console is inherited
    // and the tool's exit code returned; otherwise (Game Studio) it is launched detached. The tool loads the
    // session's assemblies, so given a session path it runs on the .NET major that session needs. An editor
    // reads the host options itself (toolReadsHostArgs): only one that understands them gets them, and it is told
    // it was re-executed; the compiler is simply started on the right major.
    public static int Run(string? executable, string description, IReadOnlyList<string> forwardedArgs, bool wait, string? sessionPath = null, bool toolReadsHostArgs = true)
    {
        if (executable is null)
        {
            Console.Error.WriteLine($"Could not find {description}.");
            return 1;
        }

        if (CreateStartInfo(executable, forwardedArgs, sessionPath, toolReadsHostArgs) is not { } startInfo)
            return 1;
        // A detached editor must not share this console: dotnet.exe is a console program and would be tied to it.
        startInfo.CreateNoWindow = !wait;

        // On macOS, a detached Game Studio starts in the bundle that it writes, else there itself after its own start.
        if (!wait && OperatingSystem.IsMacOS() && MacBundleStart.StartGameStudio(startInfo, Console.Error.WriteLine))
            return 0;

        var process = Process.Start(startInfo);
        if (process is null)
        {
            Console.Error.WriteLine($"Failed to start {executable}.");
            return 1;
        }

        if (!wait)
            return 0;

        process.WaitForExit();
        return process.ExitCode;
    }

    // Runs a located tool that answers on its output, such as a list of options, and returns its exit code and output: null
    // when it can't start, or doesn't answer within the timeout. No session: it runs on the .NET major it was built for.
    public static (int ExitCode, string Output)? Capture(string executable, IReadOnlyList<string> forwardedArgs, TimeSpan timeout)
    {
        if (CreateStartInfo(executable, forwardedArgs, sessionPath: null, toolReadsHostArgs: false, report: false) is not { } startInfo)
            return null;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.CreateNoWindow = true;
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEndAsync();
            // Read too, so that a full pipe can't block the tool
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
            return (process.ExitCode, output.Result);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    // How to start a located tool with the arguments: on the .NET major the session needs, given a session path (Run). Null
    // when no .NET can run it, which is printed when report is true.
    private static ProcessStartInfo? CreateStartInfo(string executable, IReadOnlyList<string> forwardedArgs, string? sessionPath, bool toolReadsHostArgs, bool report = true)
    {
        var appDll = Path.ChangeExtension(executable, ".dll");
        var args = forwardedArgs.ToList();
        var hostAware = !toolReadsHostArgs || DotNetHostSelector.SupportsHostSelection(appDll);
        if (!hostAware)
        {
            RemoveFrameworkOption(args);
            return DotNetHostSelector.NativeStartInfo(appDll, args);
        }

        var decision = DotNetHostSelector.ResolveFor(appDll, DotNetHostSelector.ReadNativeMajor(appDll), sessionPath, args);
        if (decision.Kind == DotNetHostSelector.DecisionKind.Missing)
        {
            if (report)
                Console.Error.WriteLine(decision.Reason);
            return null;
        }
        return decision.Kind == DotNetHostSelector.DecisionKind.Relaunch
            ? DotNetHostSelector.RelaunchStartInfo(appDll, decision.Major, args, decision.Install, marker: toolReadsHostArgs)
            : DotNetHostSelector.NativeStartInfo(appDll, args);
    }

    // Runs a Windows-only editor under Wine, detached: `wine <exe> <args>`, as a shell would. The host selection Run
    // does goes against the .NET installs of this machine, not those of the Wine prefix, so the editor is left to pick
    // its runtime itself, as when started without the CLI. Wine's own debug output is off unless WINEDEBUG says.
    public static int RunUnderWine(string executable, string description, IReadOnlyList<string> forwardedArgs)
    {
        var wine = Wine.Find();
        if (wine is null)
        {
            Console.Error.WriteLine($"Could not find wine on the PATH to run {description}.");
            return 1;
        }

        var args = forwardedArgs.ToList();
        if (!DotNetHostSelector.SupportsHostSelection(Path.ChangeExtension(executable, ".dll")))
            RemoveFrameworkOption(args);
        if (Process.Start(Wine.StartInfo(wine, [executable, .. args])) is null)
        {
            Console.Error.WriteLine($"Failed to start {executable} under Wine.");
            return 1;
        }
        return 0;
    }

    // An older editor would take the option for a session path.
    private static void RemoveFrameworkOption(List<string> args)
    {
        var index = args.IndexOf(DotNetHostSelector.FrameworkArg);
        if (index >= 0)
            args.RemoveRange(index, Math.Min(2, args.Count - index));
    }
}
