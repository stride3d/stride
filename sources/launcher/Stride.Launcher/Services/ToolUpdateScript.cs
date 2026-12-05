// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Services;

/// <summary>
/// Updates the launcher tool after the launcher has exited, since its store can't change while it runs. A script that
/// outlives the launcher waits for its process to end, runs <c>dotnet tool update</c>, writes how it ended to a result file
/// that the next start reads (<see cref="ConsumeResult"/>), and starts the launcher again through its command. The command
/// starts the version that is installed then: the new one, or the old one after a failed update.
/// </summary>
/// <remarks>
/// The launcher exits only once the script has written its first file: a policy that blocks scripts (AppLocker, a disabled
/// cmd.exe) would otherwise end the launcher at every start, with no result to report.
/// </remarks>
internal static class ToolUpdateScript
{
    /// <summary>How long the script waits for the launcher to exit, in seconds.</summary>
    const int WaitSeconds = 900;

    /// <summary>How long the launcher waits for the script to start; <c>open</c> may take a few seconds on macOS.</summary>
    static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The result when the launcher still ran at the end of the wait. Otherwise the result is the exit code of <c>dotnet tool update</c>.</summary>
    internal const string TimedOut = "timeout";

    // No character that cmd.exe or sh would read.
    static readonly string TimedOutMessage = $"The launcher did not exit within {WaitSeconds} seconds: no update.";
    const string CancelledMessage = "The launcher gave up waiting for this script to start: no update.";

    /// <summary>The bundle the macOS script runs in, and its executable.</summary>
    const string MacHelperName = "Stride Launcher Update.app";
    const string MacHelperExecutable = "update";

    /// <summary>The output of <c>dotnet tool update</c> and why a script could not start.</summary>
    public static StrideLog Log { get; } = new("update");

    static string Folder => ToolUpdateState.Folder;

    static string ResultPath => Path.Combine(Folder, "result");

    static string StartedPath => ToolUpdateState.StartedPath;

    static string CancelledPath => Path.Combine(Folder, "cancelled");

    /// <summary>The version that the script updates to, for the start that reads its result.</summary>
    static string VersionPath => Path.Combine(Folder, "version");

    /// <summary>Where the launcher keeps the update that failed on this machine (<see cref="FailedUpdate"/>).</summary>
    public static string FailurePath => Path.Combine(Folder, "failed");

    /// <summary>What a script does, whatever the shell it is written for.</summary>
    /// <param name="Variables">Set first: the launcher it starts and <c>dotnet</c> see them.</param>
    /// <param name="DownloadedArguments">The update from the packages that the launcher downloaded (<see cref="ToolUpdateDownload"/>); empty when it has none.</param>
    /// <param name="NuGetOrgArguments">The update with nuget.org alone, when there is none before or it failed.</param>
    /// <param name="UserConfigArguments">The update again with the user's NuGet config, when the one before failed.</param>
    /// <param name="StartedPath">Written first, to tell the launcher that the script runs, and deleted once the update is done (<see cref="ToolUpdateState"/>).</param>
    /// <param name="CancelledPath">Written by the launcher when the script did not start in time: on Linux and macOS, a script that starts late stops there instead of updating.</param>
    /// <param name="CommandPath">The command of the tool, which starts the launcher at the end.</param>
    /// <param name="CommandTarget">On Linux and macOS, what the command links to for this version, relative to its folder.</param>
    /// <param name="Relaunch">The arguments of that start.</param>
    internal sealed record ScriptInput(
        int ProcessId,
        string DotnetPath,
        string WorkDirectory,
        IReadOnlyList<KeyValuePair<string, string>> Variables,
        IReadOnlyList<string> DownloadedArguments,
        IReadOnlyList<string> NuGetOrgArguments,
        IReadOnlyList<string> UserConfigArguments,
        string LogPath,
        string ResultPath,
        string StartedPath,
        string CancelledPath,
        string CommandPath,
        string CommandTarget,
        IReadOnlyList<string> Relaunch);

    /// <summary>The result of the update that the previous run started; null when none ran since. It is removed, so that the next start says nothing.</summary>
    public static ToolUpdateResult? ConsumeResult()
    {
        try
        {
            if (!File.Exists(ResultPath))
                return null;
            var code = File.ReadAllText(ResultPath).Trim();
            var version = File.Exists(VersionPath) ? File.ReadAllText(VersionPath).Trim() : null;
            File.Delete(ResultPath);
            File.Delete(VersionPath);
            return new ToolUpdateResult(code, string.IsNullOrEmpty(version) ? null : version);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not read {ResultPath}: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Starts the script for this process: it updates <paramref name="packageId"/> to <paramref name="version"/> with
    /// <paramref name="dotnet"/> once this process has exited. Returns whether the script runs; why not is in <see cref="Log"/>.
    /// </summary>
    /// <param name="downloaded">The folder of the packages that the launcher downloaded, which the script tries first; null when it has none.</param>
    /// <param name="macBundle">On macOS, the bundle of the menu entry, which starts the launcher again when it exists.</param>
    public static async Task<bool> StartAsync(ToolMode tool, DotNetInstall dotnet, string packageId, string version, string? downloaded, IReadOnlyList<string> relaunch, string? macBundle)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.Delete(ResultPath);
            File.Delete(StartedPath);
            File.Delete(CancelledPath);
            File.WriteAllText(VersionPath, version);
            Log.Write($"Updating {packageId} from {tool.Version} to {version} with {dotnet.MuxerPath}, once process {Environment.ProcessId} has exited.");
            var dotnetTool = new DotNetTool(dotnet);
            var (nuGetOrg, userConfig) = dotnetTool.UpdateCommandLines(packageId, version, tool.ToolPath);
            var fromDownloaded = downloaded != null ? UpdateCommandLineFromDownloaded(dotnetTool, packageId, version, tool.ToolPath, downloaded) : [];
            var input = new ScriptInput(Environment.ProcessId, dotnet.MuxerPath, dotnetTool.WorkDirectory, [.. DotNetTool.Variables, .. dotnet.RootVariables()],
                fromDownloaded, nuGetOrg, userConfig, Log.Path, ResultPath, StartedPath, CancelledPath, tool.CommandPath,
                Path.GetRelativePath(Path.GetDirectoryName(tool.CommandPath)!, Environment.ProcessPath!), relaunch);

            var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Folder };
            string script;
            if (OperatingSystem.IsWindows())
            {
                script = Path.Combine(Folder, "update.cmd");
                File.WriteAllText(script, WindowsScript(input), new UTF8Encoding(false));
                start.FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } shell ? shell : "cmd.exe";
                // Relative to the working folder, since cmd.exe would expand a percent sign of the full path; with .\ since
                // NoDefaultCurrentDirectoryInExePath keeps cmd.exe from looking in that folder for a bare name. /v:off, since
                // the DelayedExpansion setting of the registry would expand an exclamation mark of the paths.
                foreach (var argument in new[] { "/d", "/v:off", "/c", @".\" + Path.GetFileName(script) })
                    start.ArgumentList.Add(argument);
            }
            else if (OperatingSystem.IsMacOS())
            {
                script = Path.Combine(Folder, "update.sh");
                File.WriteAllText(script, UnixScript(input, Directory.Exists(macBundle) ? macBundle : null), new UTF8Encoding(false));
                // launchd ends what an application started once it exits, a detached process too: the script runs as an
                // application of its own.
                var helper = Path.Combine(Folder, MacHelperName);
                var executable = Path.Combine(helper, "Contents", "MacOS", MacHelperExecutable);
                Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
                File.WriteAllText(Path.Combine(helper, "Contents", "Info.plist"), MacHelperInfoPlist(), new UTF8Encoding(false));
                File.WriteAllText(executable, $"#!/bin/sh\nexec /bin/sh {ShellQuote(script)}\n", new UTF8Encoding(false));
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                start.FileName = "/usr/bin/open";
                // A new instance, in the background.
                foreach (var argument in new[] { "-n", "-g", helper })
                    start.ArgumentList.Add(argument);
            }
            else
            {
                script = Path.Combine(Folder, "update.sh");
                File.WriteAllText(script, UnixScript(input, bundle: null), new UTF8Encoding(false));
                start.FileName = "/bin/sh";
                start.ArgumentList.Add("-c");
                // Detached from this process, which is about to exit.
                start.ArgumentList.Add($"nohup /bin/sh {ShellQuote(script)} >/dev/null 2>&1 &");
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start.");
            await WaitForScriptAsync(process, $"{start.FileName} {string.Join(' ', start.ArgumentList)}", StartedPath, CancelledPath, StartTimeout);
            Log.Write($"Started {script}.");
            if (OperatingSystem.IsWindows())
                WriteScriptProcessId(process.Id);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Log.Write($"The update could not be started: {e}");
            return false;
        }
    }

    /// <summary>The update from the packages in <paramref name="folder"/>, or none when its NuGet config can't be written there: the script then downloads them itself.</summary>
    internal static IReadOnlyList<string> UpdateCommandLineFromDownloaded(DotNetTool dotnetTool, string packageId, string version, string? toolPath, string folder)
    {
        try
        {
            return dotnetTool.UpdateCommandLineFromFolder(packageId, version, toolPath, folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"The update can't use the packages in {folder}: {e.Message}");
            return [];
        }
    }

    /// <summary>Writes the process of the Windows script, which can't tell its own, for the starts that come during the update.</summary>
    static void WriteScriptProcessId(int processId)
    {
        try
        {
            File.WriteAllText(StartedPath, processId.ToString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Those starts then go by the age of the file.
            Log.Write($"Could not write {StartedPath}: {e.Message}");
        }
    }

    /// <summary>Waits up to <paramref name="timeout"/> for the script started by <paramref name="process"/> to write <paramref name="startedPath"/>, and throws when it doesn't.</summary>
    internal static async Task WaitForScriptAsync(Process process, string commandLine, string startedPath, string cancelledPath, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (!File.Exists(startedPath))
        {
            // cmd.exe runs the script to its end, so it can't end first. open and sh -c return at once, with 0 when the script goes on.
            if (process.HasExited && (OperatingSystem.IsWindows() || process.ExitCode != 0) && !File.Exists(startedPath))
                throw new InvalidOperationException($"{commandLine} ended with {process.ExitCode} before the script started.");
            if (elapsed.Elapsed > timeout)
            {
                // A script that starts late would update after the launcher said that it could not. open and sh -c have
                // already returned, so there is nothing to kill: the script stops at the file.
                if (OperatingSystem.IsWindows())
                    process.Kill(entireProcessTree: true);
                else
                    File.WriteAllText(cancelledPath, "");
                throw new InvalidOperationException($"{commandLine} did not start the script within {timeout.TotalSeconds} seconds.");
            }
            await Task.Delay(100);
        }
    }

    /// <summary>The script run by <c>cmd.exe</c>, without a console window.</summary>
    internal static string WindowsScript(ScriptInput input)
    {
        var script = new StringBuilder();
        void Line(string text) => script.Append(text).Append("\r\n");
        var log = BatchArgument(input.LogPath);
        var result = BatchArgument(input.ResultPath);
        var started = BatchArgument(input.StartedPath);

        // The tools of Windows by their path: a find.exe of another kind may come first in the PATH.
        const string system = "\"%SystemRoot%\\System32\\";
        Line("@echo off");
        // The file is UTF-8: paths keep their characters whatever the code page of the console.
        Line($"{system}chcp.com\" 65001 >nul");
        Line($"type nul >{started}");
        Line("setlocal enableextensions");
        foreach (var (name, value) in input.Variables)
            Line($"set \"{name}={value.Replace("%", "%%", StringComparison.Ordinal)}\"");
        Line($"cd /d {BatchArgument(input.WorkDirectory)}");
        Line("set /a tries=0");
        Line(":wait");
        // tasklist writes the PID between spaces; with no such process, a message without it.
        Line($"{system}tasklist.exe\" /FI \"PID eq {input.ProcessId}\" /NH 2>nul | {system}find.exe\" \" {input.ProcessId} \" >nul");
        Line("if errorlevel 1 goto update");
        Line("set /a tries+=1");
        Line($"if %tries% geq {WaitSeconds} goto timeout");
        // About a second, without the console that timeout.exe reads.
        Line($"{system}ping.exe\" -n 2 127.0.0.1 >nul");
        Line("goto wait");
        Line(":timeout");
        Line($">>{log} echo {TimedOutMessage}");
        Line($">{result} echo {TimedOut}");
        Line($"del /f /q {started} 2>nul");
        Line("exit /b 2");
        Line(":update");
        var attempts = Attempts(input);
        for (var i = 0; i < attempts.Count; i++)
        {
            if (i > 0)
            {
                Line("if %errorlevel% equ 0 goto done");
                Line($">>{log} echo {attempts[i].Message}");
            }
            Line($"{BatchArgument(input.DotnetPath)}{BatchArguments(attempts[i].Arguments)} >>{log} 2>&1");
        }
        Line(":done");
        Line($">{result} echo %errorlevel%");
        Line($"del /f /q {started} 2>nul");
        // Without call, the script becomes the command: it runs the launcher in this console, which has no window.
        Line(BatchArgument(input.CommandPath) + BatchArguments(input.Relaunch));
        return script.ToString();
    }

    /// <summary>The script run by <c>/bin/sh</c>, on Linux and macOS.</summary>
    /// <param name="bundle">On macOS, the bundle that starts the launcher again, else null.</param>
    internal static string UnixScript(ScriptInput input, string? bundle)
    {
        var script = new StringBuilder();
        void Line(string text) => script.Append(text).Append('\n');
        var dotnet = ShellQuote(input.DotnetPath);
        var log = ShellQuote(input.LogPath);
        var result = ShellQuote(input.ResultPath);
        var started = ShellQuote(input.StartedPath);
        var cancelled = ShellQuote(input.CancelledPath);

        Line("#!/bin/sh");
        Line($"echo $$ > {started}");
        // Set here, not inherited: on macOS the script runs in a bundle that open starts with an environment of its own.
        foreach (var (name, value) in input.Variables)
            Line($"export {name}={ShellQuote(value)}");
        Line($"cd {ShellQuote(input.WorkDirectory)}");
        Line("tries=0");
        Line($"while kill -0 {input.ProcessId} 2>/dev/null && [ ! -e {cancelled} ]; do");
        Line("  tries=$((tries + 1))");
        Line($"  if [ \"$tries\" -ge {WaitSeconds} ]; then echo \"{TimedOutMessage}\" >> {log}; echo {TimedOut} > {result}; rm -f {started}; exit 2; fi");
        Line("  sleep 1");
        Line("done");
        // The launcher writes it before it can exit, so after the wait it is there when this script started too late. No
        // result: the launcher already said that the update could not start.
        Line($"if [ -e {cancelled} ]; then echo \"{CancelledMessage}\" >> {log}; rm -f {started}; exit 3; fi");
        var attempts = Attempts(input);
        Line($"{dotnet}{ShellArguments(attempts[0].Arguments)} >> {log} 2>&1");
        Line("code=$?");
        foreach (var (arguments, message) in attempts.Skip(1))
        {
            Line("if [ \"$code\" -ne 0 ]; then");
            Line($"  echo \"{message}\" >> {log}");
            Line($"  {dotnet}{ShellArguments(arguments)} >> {log} 2>&1");
            Line("  code=$?");
            Line("fi");
        }
        // A failed update puts the command back as an apphost of a DLL that a tool of one RID doesn't have, not as the link
        // to the executable it was (every SDK 10.0 on Linux, 10.0.404 included: https://github.com/dotnet/sdk/issues/57406; on
        // macOS, 10.0.404 and 10.0.107 keep the link). It can go once the launcher requires an SDK with the fix: today it takes
        // any 10.0.x that is not a preview.
        var command = ShellQuote(input.CommandPath);
        Line($"if [ \"$code\" -ne 0 ] && [ ! -L {command} ]; then");
        Line($"  echo {ShellQuote($"Linking {input.CommandPath} to {input.CommandTarget} again.")} >> {log}");
        Line($"  ln -sf {ShellQuote(input.CommandTarget)} {command}");
        Line("fi");
        Line($"echo \"$code\" > {result}");
        Line($"rm -f {started}");
        // The bundle shows the launcher in the Dock; started from the helper bundle, which runs in the background, it wouldn't.
        if (bundle != null)
            Line($"/usr/bin/open{ShellArguments(MacBundleStart.OpenArguments(bundle, input.Relaunch))} && exit 0");
        Line($"exec {ShellQuote(input.CommandPath)}{ShellArguments(input.Relaunch)} >/dev/null 2>&1");
        return script.ToString();
    }

    /// <summary>
    /// The updates that a script runs until one succeeds, each with what it logs before it runs after a failure (no character
    /// that cmd.exe or sh would read).
    /// </summary>
    static List<(IReadOnlyList<string> Arguments, string Message)> Attempts(ScriptInput input)
    {
        List<(IReadOnlyList<string>, string)> attempts = [];
        if (input.DownloadedArguments.Count > 0)
            attempts.Add((input.DownloadedArguments, ""));
        attempts.Add((input.NuGetOrgArguments, "Trying again with nuget.org."));
        attempts.Add((input.UserConfigArguments, "Trying again with the user's NuGet config."));
        return attempts;
    }

    /// <summary>
    /// The <c>Info.plist</c> of the bundle that the macOS script runs in: in the background, without a Dock icon or a menu bar.
    /// A script has no architecture, so without <c>LSArchitecturePriority</c> LaunchServices would take the bundle for x86_64,
    /// and refuse it (-10669) on a Mac without Rosetta.
    /// </summary>
    internal static string MacHelperInfoPlist() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>CFBundleName</key><string>Stride Launcher Update</string>
          <key>CFBundleIdentifier</key><string>{LauncherBundle.Identifier}.update</string>
          <key>CFBundleExecutable</key><string>{MacHelperExecutable}</string>
          <key>CFBundlePackageType</key><string>APPL</string>
          <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
          <key>LSArchitecturePriority</key><array><string>arm64</string></array>
          <key>LSBackgroundOnly</key><true/>
        </dict>
        </plist>

        """.ReplaceLineEndings("\n");

    /// <summary>
    /// <paramref name="value"/> as one quoted word of a batch file, as a program reads its command line: a trailing backslash is
    /// doubled so that it doesn't escape the closing quote, and a percent sign is doubled so that it doesn't start a variable.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> holds a quote, which would end the quoting for cmd.exe.</exception>
    internal static string BatchArgument(string value)
    {
        if (value.Contains('"'))
            throw new ArgumentException("A quote can't be passed through a batch file.", nameof(value));
        var trailingBackslashes = value.Length - value.TrimEnd('\\').Length;
        return "\"" + value.Replace("%", "%%", StringComparison.Ordinal) + new string('\\', trailingBackslashes) + "\"";
    }

    static string BatchArguments(IEnumerable<string> arguments) => string.Concat(arguments.Select(a => " " + BatchArgument(a)));

    /// <summary><paramref name="value"/> as one word of a shell script.</summary>
    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    static string ShellArguments(IEnumerable<string> arguments) => string.Concat(arguments.Select(a => " " + ShellQuote(a)));
}

/// <summary>
/// How an update script ended: the exit code of <c>dotnet tool update</c>, or <see cref="ToolUpdateScript.TimedOut"/>; and the
/// version it updated to, null when that file is missing.
/// </summary>
internal sealed record ToolUpdateResult(string Code, string? Version = null)
{
    public bool Succeeded => Code == "0";
}
