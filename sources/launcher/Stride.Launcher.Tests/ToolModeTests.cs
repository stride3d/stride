// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using Stride.Core;
using Stride.Core.Presentation.Avalonia.Windows;
using Stride.DotNetEnvironment;
using Stride.Launcher.Services;
using Xunit;

namespace Stride.Launcher.Tests;

public sealed class ToolModeTests
{
    static readonly string Tools = Path.Combine(Path.GetTempPath(), "home", ".dotnet", "tools");

    [Fact]
    public void Parse_ReadsTheStorePath()
    {
        var package = Path.Combine(Tools, ".store", "stride.launcher");
        var executable = Path.Combine(package, "7.0.1", "stride.launcher.win-x64", "7.0.1", "tools", "net10.0", "win-x64", "Stride.Launcher.exe");

        Assert.Equal(new ToolMode(Tools, package, "7.0.1"), ToolMode.Parse(executable));
    }

    [Theory]
    [InlineData("Programs", "Stride", "Stride.Launcher.exe")]
    [InlineData(".store", "Stride.Launcher.exe")]
    [InlineData(".store", "stride.launcher", "Stride.Launcher.exe")]
    public void Parse_OutsideAVersionOfTheStore_IsNull(params string[] names)
    {
        Assert.Null(ToolMode.Parse(Path.Combine([Tools, .. names])));
    }

    [Fact]
    public void Parse_WithoutPath_IsNull()
    {
        Assert.Null(ToolMode.Parse(null));
    }

    [Theory]
    [InlineData("Stride Launcher\n\nupdate: reinstall-below=7.0.0", 10)]
    [InlineData("update: requires-dotnet=11", 11)]
    public void UpdateRules_RequiredSdk_IsTen_UnlessTheRuleSaysOtherwise(string description, int major)
    {
        Assert.Equal(major, UpdateLine.Parse(description).RequiredSdkMajor);
    }

    [Fact]
    public void ChooseUpdate_ForTheTool_TakesTheFirstCheckpoint()
    {
        var rules = new[] { "update:", "update: checkpoint requires-dotnet=11", "update:" }.Select(UpdateLine.Parse).ToList();

        Assert.Equal(1, SelfUpdater.ChooseUpdate(rules));
        Assert.Equal(11, rules[1].RequiredSdkMajor);
    }

    [Fact]
    public void UpdateCommandLines_FirstWithNuGetOrgAlone_ThenWithTheUserConfig()
    {
        using var data = new TempFolder();
        var tool = new DotNetTool(DotNetInstall.FromRoot(data.Path), dataDirectory: data.Path);

        var (nuGetOrg, userConfig) = tool.UpdateCommandLines("Stride.Launcher", "7.0.1");

        Assert.Equal(["tool", "update", "--global", "Stride.Launcher", "--version", "7.0.1", "--allow-downgrade"], userConfig);
        Assert.Equal([.. userConfig, "--configfile", Path.Combine(data.Path, "dotnet-tool-config", "nuget.config")], nuGetOrg);
        Assert.True(File.Exists(Path.Combine(tool.WorkDirectory, "global.json")));
        Assert.Equal(["tool", "update", "--tool-path", @"C:\t", "Stride.Launcher"], tool.UpdateCommandLines("Stride.Launcher", toolPath: @"C:\t").UserConfig);
    }

    [Fact]
    public void ToolPath_IsNullForTheGlobalTools()
    {
        Assert.Null(new ToolMode(ToolShim.ToolsDirectory(), "", "7.0.0").ToolPath);
        Assert.Equal(Tools, new ToolMode(Tools, "", "7.0.0").ToolPath);
    }

    /// <summary>A DOTNET_CLI_HOME under a link that is not its last part, as /tmp on macOS, still names the global tools.</summary>
    [Fact]
    public void ToolPath_ResolvesALinkInAnyPartOfThePath()
    {
        using var folder = new TempFolder();
        var real = Path.Combine(folder.Path, "real");
        var tools = Path.Combine(real, "clihome", ".dotnet", "tools");
        Directory.CreateDirectory(tools);
        var link = Path.Combine(folder.Path, "link");
        try
        {
            Directory.CreateSymbolicLink(link, real);
        }
        // Creating a link on Windows needs developer mode or administrator rights.
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        var linkedTools = ToolShim.ToolsDirectory(name => name == "DOTNET_CLI_HOME" ? Path.Combine(link, "clihome") : null, folder.Path);
        var other = Path.Combine(folder.Path, "other", ".dotnet", "tools");
        Directory.CreateDirectory(other);

        Assert.Null(new ToolMode(tools, "", "7.0.0").ToolPathFor(linkedTools));
        Assert.Null(new ToolMode(linkedTools, "", "7.0.0").ToolPathFor(tools));
        Assert.Equal(tools, new ToolMode(tools, "", "7.0.0").ToolPathFor(other));
    }

    [Theory]
    [InlineData(@"C:\a b\c", "\"C:\\a b\\c\"")]
    [InlineData(@"C:\dir\", "\"C:\\dir\\\\\"")]
    [InlineData("100%", "\"100%%\"")]
    public void BatchArgument_Quotes(string value, string expected)
    {
        Assert.Equal(expected, ToolUpdateScript.BatchArgument(value));
    }

    [Fact]
    public void BatchArgument_RefusesAQuote()
    {
        Assert.Throws<ArgumentException>(() => ToolUpdateScript.BatchArgument("a\" & calc"));
    }

    [Fact]
    public void ShellQuote_EscapesApostrophes()
    {
        Assert.Equal("'it'\\''s'", ToolUpdateScript.ShellQuote("it's"));
    }

    [Fact]
    public void UnixScript_OpensTheBundle_ElseRunsTheCommand()
    {
        var input = Input(command: "/home/u/.dotnet/tools/stride-launcher", relaunch: ["a b"]);

        var withBundle = ToolUpdateScript.UnixScript(input, "/Users/u/Applications/Stride Launcher.app");
        var withoutBundle = ToolUpdateScript.UnixScript(input, bundle: null);

        Assert.Contains("/usr/bin/open -n '/Users/u/Applications/Stride Launcher.app' --args 'a b' && exit 0\n", withBundle);
        Assert.EndsWith("exec '/home/u/.dotnet/tools/stride-launcher' 'a b' >/dev/null 2>&1\n", withoutBundle);
        Assert.DoesNotContain("/usr/bin/open", withoutBundle);
        Assert.Contains("export DOTNET_ROOT='/usr/share/dotnet'\n", withoutBundle);
        Assert.Contains("while kill -0 42 2>/dev/null && [ ! -e '/home/u/.local/share/stride/update/cancelled' ]; do\n", withoutBundle);
        Assert.StartsWith("#!/bin/sh\necho $$ > '/home/u/.local/share/stride/update/started'\n", withoutBundle);
        Assert.Contains("echo \"$code\" > '/home/u/.local/share/stride/update/result'\nrm -f '/home/u/.local/share/stride/update/started'\n", withoutBundle);
        Assert.Contains("if [ \"$code\" -ne 0 ] && [ ! -L '/home/u/.dotnet/tools/stride-launcher' ]; then\n", withoutBundle);
        Assert.Contains("  ln -sf '.store/stride.launcher/7.0.0/stride.launcher.linux-x64/7.0.0/tools/net10.0/linux-x64/Stride.Launcher' '/home/u/.dotnet/tools/stride-launcher'\n", withoutBundle);
    }

    /// <summary>
    /// The Unix script in /bin/sh: it waits for the process, retries with the user's config, writes the result, says that it
    /// is done and starts the command.
    /// </summary>
    [Fact]
    public async Task UnixScript_WaitsUpdatesAndStartsTheCommand()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new TempFolder("with space ' $x ");
        using var waited = Process.Start(new ProcessStartInfo("sleep", "2") { UseShellExecute = false })!;
        var input = UnixScriptRun(folder.Path, waited.Id);

        await RunUnixScriptAsync(input);

        Assert.True(waited.HasExited);
        Assert.False(File.Exists(input.StartedPath));
        Assert.Equal("0", File.ReadAllText(input.ResultPath).Trim());
        Assert.Equal(["tool update nuget.org", "tool update user"], File.ReadAllLines(Path.Combine(folder.Path, "dotnet.txt")));
        Assert.Contains("Trying again with the user's NuGet config.", File.ReadAllText(input.LogPath));
        Assert.Equal("a b", File.ReadAllText(Path.Combine(folder.Path, "relaunched.txt")).Trim());
    }

    /// <summary>
    /// The Windows script in cmd.exe: it says that it started, waits for the process, retries with the user's config, writes
    /// the result, says that it is done and starts the command.
    /// </summary>
    [Fact]
    public async Task WindowsScript_WaitsUpdatesAndStartsTheCommand()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var folder = new TempFolder("with space %PATH% é ");
        var marker = Path.Combine(folder.Path, "relaunched.txt");
        var command = Path.Combine(folder.Path, "stride-launcher.cmd");
        File.WriteAllText(command, $"@echo off\r\nchcp 65001 >nul\r\n> \"{marker.Replace("%", "%%")}\" echo %* %STRIDE_TEST%\r\n", new System.Text.UTF8Encoding(false));
        using var waited = Process.Start(new ProcessStartInfo("ping", "-n 3 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        // A real dotnet: an unknown option fails, as the first update would, then --version succeeds.
        var input = new ToolUpdateScript.ScriptInput(waited.Id, DotNetInstall.Current()!.MuxerPath, folder.Path, [new("STRIDE_TEST", "x%y")],
            NuGetOrgArguments: ["--no-such-option"], UserConfigArguments: ["--version"],
            Path.Combine(folder.Path, "update.log"), Path.Combine(folder.Path, "result"), Path.Combine(folder.Path, "started"), Path.Combine(folder.Path, "cancelled"), command, "", ["a b", "100%"]);
        var script = Path.Combine(folder.Path, "update.cmd");
        File.WriteAllText(script, ToolUpdateScript.WindowsScript(input), new System.Text.UTF8Encoding(false));

        // As ToolUpdateScript.Start runs it.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder.Path };
        foreach (var argument in new[] { "/d", "/c", @".\update.cmd" })
            start.ArgumentList.Add(argument);
        using (var process = Process.Start(start)!)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
        }

        Assert.True(waited.HasExited);
        Assert.False(File.Exists(input.StartedPath));
        Assert.Equal("0", File.ReadAllText(input.ResultPath).Trim());
        Assert.Contains("Trying again with the user's NuGet config.", File.ReadAllText(input.LogPath));
        Assert.Equal("\"a b\" \"100%\" x%y", File.ReadAllText(marker).Trim());
    }

    /// <summary>A cmd.exe that ends without the file, as when a policy blocks the script, fails at once; one that writes it succeeds.</summary>
    [Fact]
    public async Task WaitForScript_FailsWhenTheShellEndsWithoutStarting()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var folder = new TempFolder();
        var started = Path.Combine(folder.Path, "started");
        Process Cmd(string command)
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder.Path };
            foreach (var argument in new[] { "/d", "/c", command })
                start.ArgumentList.Add(argument);
            return Process.Start(start)!;
        }

        var cancelled = Path.Combine(folder.Path, "cancelled");
        using (var blocked = Cmd("exit 1"))
        {
            var elapsed = Stopwatch.StartNew();
            await Assert.ThrowsAsync<InvalidOperationException>(() => ToolUpdateScript.WaitForScriptAsync(blocked, "cmd", started, cancelled, TimeSpan.FromSeconds(20)));
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10));
        }
        using (var runs = Cmd("type nul >started& ping -n 2 127.0.0.1 >nul"))
            await ToolUpdateScript.WaitForScriptAsync(runs, "cmd", started, cancelled, TimeSpan.FromSeconds(20));
        Assert.False(File.Exists(cancelled));
    }

    /// <summary>
    /// An sh -c that returns 0 without the script having started, as open and nohup do: the launcher gives up and leaves the
    /// file that stops the script if it starts later.
    /// </summary>
    [Fact]
    public async Task WaitForScript_TellsALateScriptToStop()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new TempFolder();
        var cancelled = Path.Combine(folder.Path, "cancelled");
        using var shell = Process.Start(new ProcessStartInfo("/bin/sh", "-c true") { UseShellExecute = false })!;

        await Assert.ThrowsAsync<InvalidOperationException>(() => ToolUpdateScript.WaitForScriptAsync(shell, "sh", Path.Combine(folder.Path, "started"), cancelled, TimeSpan.FromSeconds(1)));

        Assert.True(File.Exists(cancelled));
    }

    /// <summary>A Unix script that starts after the launcher gave up stops at once, without an update, a result or a new start.</summary>
    [Fact]
    public async Task UnixScript_StopsWhenTheLauncherGaveUp()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new TempFolder();
        using var launcher = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        try
        {
            var input = UnixScriptRun(folder.Path, launcher.Id);
            File.WriteAllText(input.CancelledPath, "");

            var elapsed = Stopwatch.StartNew();
            await RunUnixScriptAsync(input);

            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10));
            Assert.False(File.Exists(input.StartedPath));
            Assert.False(File.Exists(input.ResultPath));
            Assert.False(File.Exists(Path.Combine(folder.Path, "dotnet.txt")));
            Assert.False(File.Exists(Path.Combine(folder.Path, "relaunched.txt")));
            Assert.Contains("gave up waiting for this script", File.ReadAllText(input.LogPath));
        }
        finally
        {
            launcher.Kill();
        }
    }

    [Fact]
    public void ConsumeResult_ReportsSuccessOnlyForZero()
    {
        Assert.True(new ToolUpdateResult("0").Succeeded);
        Assert.False(new ToolUpdateResult("1").Succeeded);
        Assert.False(new ToolUpdateResult(ToolUpdateScript.TimedOut).Succeeded);
    }

    static readonly Version Carried = new(7, 1, 0);

    [Fact]
    public void Decide_NoSetup_InstallsPerUser()
    {
        Assert.Equal(SetupAction.InstallPerUser, BootstrapperSetup.Decide(Carried, null, null));
    }

    [Theory]
    [InlineData("7.0.0", nameof(SetupAction.UpgradePerUser))]
    [InlineData("7.1.0", nameof(SetupAction.None))]
    [InlineData("7.2.0", nameof(SetupAction.None))]
    public void Decide_PerUser_UpgradesAnOlderOne(string installed, string expected)
    {
        Assert.Equal(Enum.Parse<SetupAction>(expected), BootstrapperSetup.Decide(Carried, Installed(installed, perMachine: false), null));
    }

    [Theory]
    // A 6.x launcher, or migrated by swap: the current bootstrapper in a 6.0.x product.
    [InlineData("6.0.199", nameof(SetupAction.AskPerMachine))]
    [InlineData("7.0.0", nameof(SetupAction.AskPerMachine))]
    [InlineData("7.1.0", nameof(SetupAction.None))]
    [InlineData("7.2.0", nameof(SetupAction.None))]
    public void Decide_PerMachine_AsksForAnOlderOne(string installed, string expected)
    {
        Assert.Equal(Enum.Parse<SetupAction>(expected), BootstrapperSetup.Decide(Carried, Installed(installed, perMachine: true), null));
    }

    [Theory]
    [InlineData("7.1.0", nameof(SetupAction.None))]
    [InlineData("7.0.0", nameof(SetupAction.AskPerMachine))]
    public void Decide_SkippedVersion_IsNotAskedAgain(string skipped, string expected)
    {
        Assert.Equal(Enum.Parse<SetupAction>(expected), BootstrapperSetup.Decide(Carried, Installed("6.0.199", perMachine: true), new Version(skipped)));
    }

    [Fact]
    public void Choose_PrefersThePerUserInstall()
    {
        var perMachine = Installed("6.0.199", perMachine: true);
        var perUser = Installed("7.0.0", perMachine: false);

        Assert.Same(perUser, BootstrapperSetup.Choose([perMachine, perUser]));
        Assert.Same(perMachine, BootstrapperSetup.Choose([perMachine]));
        Assert.Null(BootstrapperSetup.Choose([]));
    }

    [Theory]
    [InlineData("/home/u/.dotnet/tools/stride-launcher", "\"/home/u/.dotnet/tools/stride-launcher\"")]
    [InlineData("/home/a b/$x`y\"z\\w%", "\"/home/a b/\\\\$x\\\\`y\\\\\"z\\\\\\\\w%%\"")]
    public void ExecArgument_QuotesAndEscapes(string value, string expected)
    {
        Assert.Equal(expected, DesktopEntry.ExecArgument(value));
    }

    [Fact]
    public void LinuxDesktopFile_StartsTheCommandWithItsDotNet()
    {
        var entry = DesktopEntry.LinuxDesktopFile("/home/u/.dotnet/tools/stride-launcher", [new("DOTNET_ROOT", "/home/u/.dotnet")], "/home/u/.local/share/icons/stride-launcher.png");

        Assert.Contains("\nExec=env \"DOTNET_ROOT=/home/u/.dotnet\" \"/home/u/.dotnet/tools/stride-launcher\"\n", entry);
        Assert.Contains("\nTryExec=/home/u/.dotnet/tools/stride-launcher\n", entry);
        Assert.Contains("\nIcon=/home/u/.local/share/icons/stride-launcher.png\n", entry);
        Assert.Contains("\nStartupWMClass=Stride.Launcher\n", entry);
        Assert.StartsWith("[Desktop Entry]\n", entry);
    }

    [Fact]
    public void MacExecutable_ExportsTheRootAndPassesTheArguments()
    {
        var script = DesktopEntry.MacExecutable("/Users/u/.dotnet/tools/stride-launcher", [new("DOTNET_ROOT", "/usr/local/share/dotnet")], "/Users/u/Applications/Stride Launcher.app");

        Assert.StartsWith("#!/bin/sh\nif [ ! -x '/Users/u/.dotnet/tools/stride-launcher' ]; then\n  rm -rf '/Users/u/Applications/Stride Launcher.app'\n", script);
        Assert.EndsWith("\nfi\nexport DOTNET_ROOT='/usr/local/share/dotnet'\nexec '/Users/u/.dotnet/tools/stride-launcher' \"$@\"\n", script);
    }

    /// <summary>
    /// The script of the macOS bundle in /bin/sh, with a stand-in for osascript: it starts the command while it exists, then
    /// removes its bundle and says why.
    /// </summary>
    [Fact]
    public async Task MacExecutable_RemovesItsBundle_OnceTheCommandIsGone()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new TempFolder("with space ' $x ");
        var bundle = Path.Combine(folder.Path, "Stride Launcher.app");
        var executable = Path.Combine(bundle, "Contents", "MacOS", "stride-launcher");
        var command = Path.Combine(folder.Path, "stride-launcher");
        var output = Path.Combine(folder.Path, "output.txt");
        var bin = Path.Combine(folder.Path, "bin");
        async Task<int> Run(params string[] arguments)
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            start.Environment["PATH"] = bin + ":/usr/bin:/bin";
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode;
        }
        WriteExecutable(command, $"#!/bin/sh\necho \"$STRIDE_TEST $*\" > {ToolUpdateScript.ShellQuote(output)}\n");
        WriteExecutable(Path.Combine(bin, "osascript"), $"#!/bin/sh\nprintf '%s\\n' \"$@\" > {ToolUpdateScript.ShellQuote(output)}\n");
        WriteExecutable(executable, DesktopEntry.MacExecutable(command, [new("STRIDE_TEST", "x")], bundle));

        Assert.Equal(0, await Run("a b"));
        Assert.Equal("x a b", File.ReadAllText(output).Trim());

        File.Delete(command);
        Assert.Equal(1, await Run());
        Assert.False(Directory.Exists(bundle));
        Assert.Contains($"The command {command} is gone", File.ReadAllText(output));
    }

    /// <summary>Both bundles run a script: they are valid plists that ask for arm64, which needs no Rosetta.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MacInfoPlists_AskForArm64(bool helper)
    {
        var plist = helper ? ToolUpdateScript.MacHelperInfoPlist() : DesktopEntry.MacInfoPlist(hasIcon: true);
        using var reader = System.Xml.XmlReader.Create(new StringReader(plist), new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore });
        var keys = System.Xml.Linq.XDocument.Load(reader).Root!.Element("dict")!.Elements().ToList();

        var index = keys.FindIndex(e => e.Name == "key" && e.Value == "LSArchitecturePriority");
        Assert.True(index >= 0);
        Assert.Equal(["arm64"], keys[index + 1].Elements("string").Select(e => e.Value));
    }

    [Fact]
    public void LargestPng_TakesTheLargestPngImage_OfTheLauncherIcon()
    {
        var icon = Path.Combine(SourceDirectory(), "..", "Stride.Launcher", "Assets", "Launcher.ico");
        using var stream = File.OpenRead(icon);

        var png = MacDockIcon.LargestPng(stream);

        Assert.NotNull(png);
        Assert.Equal(0x89, png[0]);
        // The width in the IHDR chunk.
        Assert.Equal(256, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
    }

    [Fact]
    public void Icns_HoldsOneImage()
    {
        byte[] png = [1, 2, 3];

        var icns = DesktopEntry.Icns(png);

        Assert.Equal("icns"u8.ToArray(), icns[..4]);
        Assert.Equal(icns.Length, BinaryPrimitives.ReadInt32BigEndian(icns.AsSpan(4)));
        Assert.Equal("ic08"u8.ToArray(), icns[8..12]);
        Assert.Equal(8 + png.Length, BinaryPrimitives.ReadInt32BigEndian(icns.AsSpan(12)));
        Assert.Equal(png, icns[16..]);
    }

    static InstalledSetup Installed(string product, bool perMachine)
        => new("{00000000-0000-0000-0000-000000000000}", new Version(product), perMachine, @"C:\Stride\Stride.Launcher.exe");

    static ToolUpdateScript.ScriptInput Input(string command, IReadOnlyList<string> relaunch)
        => new(42, "/usr/share/dotnet/dotnet", "/home/u/.local/share/stride/dotnet-tool", [new("DOTNET_ROOT", "/usr/share/dotnet")],
            ["tool", "update", "--configfile", "/c/nuget.config"], ["tool", "update"], "/home/u/.local/share/stride/logs/update.log", "/home/u/.local/share/stride/update/result",
            "/home/u/.local/share/stride/update/started", "/home/u/.local/share/stride/update/cancelled", command, ".store/stride.launcher/7.0.0/stride.launcher.linux-x64/7.0.0/tools/net10.0/linux-x64/Stride.Launcher", relaunch);

    /// <summary>
    /// The input of a Unix script that runs in <paramref name="folder"/>: its dotnet writes its arguments to <c>dotnet.txt</c>
    /// and fails with nuget.org alone, and its command writes its arguments to <c>relaunched.txt</c>.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    static ToolUpdateScript.ScriptInput UnixScriptRun(string folder, int processId)
    {
        var dotnet = Path.Combine(folder, "dotnet");
        var command = Path.Combine(folder, "stride-launcher");
        WriteExecutable(dotnet, $"#!/bin/sh\necho \"$*\" >> {ToolUpdateScript.ShellQuote(Path.Combine(folder, "dotnet.txt"))}\n[ \"$3\" = user ]\n");
        WriteExecutable(command, $"#!/bin/sh\necho \"$*\" > {ToolUpdateScript.ShellQuote(Path.Combine(folder, "relaunched.txt"))}\n");
        return new(processId, dotnet, folder, [], ["tool", "update", "nuget.org"], ["tool", "update", "user"], Path.Combine(folder, "update.log"),
            Path.Combine(folder, "result"), Path.Combine(folder, "started"), Path.Combine(folder, "cancelled"), command, "stride-launcher", ["a b"]);
    }

    /// <summary>Runs the Unix script of <paramref name="input"/> to its end.</summary>
    static async Task RunUnixScriptAsync(ToolUpdateScript.ScriptInput input)
    {
        var script = Path.Combine(input.WorkDirectory, "update.sh");
        File.WriteAllText(script, ToolUpdateScript.UnixScript(input, bundle: null), new System.Text.UTF8Encoding(false));
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = input.WorkDirectory };
        start.ArgumentList.Add(script);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
    }

    [UnsupportedOSPlatform("windows")]
    static void WriteExecutable(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    static string SourceDirectory([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    sealed class TempFolder : IDisposable
    {
        public string Path { get; }

        public TempFolder(string prefix = "stride-tool-tests-")
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
