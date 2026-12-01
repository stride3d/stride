// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Stride.DotNetEnvironment;
using Xunit;
using static Stride.DotNetEnvironment.DotNetInstall;

namespace Stride.Launcher.Tests;

public class DotNetEnvironmentTests
{
    static Func<string, string?> Variables(params (string Name, string Value)[] values)
        => name => values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    [Fact]
    public void Windows_candidates_go_from_the_path_to_the_apphost_variables_to_the_user_and_machine_folders()
    {
        var variables = Variables(
            ("PATH", @"C:\x86\dotnet;""C:\Quoted Folder"";;C:\Windows"),
            ("DOTNET_ROOT_X64", @"D:\arch"),
            ("DOTNET_ROOT", @"D:\root"),
            ("LOCALAPPDATA", @"C:\Users\u\AppData\Local"),
            ("ProgramW6432", @"C:\Program Files"),
            ("ProgramFiles", @"C:\Program Files (x86)"));

        Assert.Equal(
            [@"C:\x86\dotnet", @"C:\Quoted Folder", @"C:\Windows", @"D:\arch", @"D:\root", @"C:\Users\u\.dotnet",
             @"C:\Users\u\AppData\Local\Microsoft\dotnet", @"C:\Program Files\dotnet", @"C:\Program Files\dotnet\x64"],
            CandidateDirectories(variables, @"C:\Users\u", HostOS.Windows, Architecture.X64));
    }

    [Fact]
    public void Only_the_x64_search_looks_in_the_x64_folder_of_windows_on_arm()
    {
        var variables = Variables(("ProgramW6432", @"C:\Program Files"));

        Assert.Equal(@"C:\Program Files\dotnet\x64", CandidateDirectories(variables, @"C:\Users\u", HostOS.Windows, Architecture.X64).Last());
        Assert.Equal(@"C:\Program Files\dotnet", CandidateDirectories(variables, @"C:\Users\u", HostOS.Windows, Architecture.Arm64).Last());
    }

    [Fact]
    public void Only_the_variable_of_the_architecture_searched_is_read()
    {
        var variables = Variables(("DOTNET_ROOT_X64", @"D:\x64"), ("DOTNET_ROOT_ARM64", @"D:\arm64"));

        var candidates = CandidateDirectories(variables, @"C:\Users\u", HostOS.Windows, Architecture.Arm64).ToList();

        Assert.Contains(@"D:\arm64", candidates);
        Assert.DoesNotContain(@"D:\x64", candidates);
    }

    [Fact]
    public void Windows_takes_program_files_when_there_is_no_native_variable()
    {
        var candidates = CandidateDirectories(Variables(("ProgramFiles", @"C:\Program Files")), @"C:\Users\u", HostOS.Windows, Architecture.Arm64);

        Assert.Equal(@"C:\Program Files\dotnet", candidates.Last());
    }

    [Fact]
    public void Linux_candidates_end_with_the_distribution_and_snap_folders()
    {
        var variables = Variables(("PATH", "/home/u/bin:/usr/bin"), ("DOTNET_ROOT", "/opt/dotnet"));

        Assert.Equal(
            ["/home/u/bin", "/usr/bin", "/opt/dotnet", "/home/u/.dotnet", "/usr/share/dotnet", "/usr/lib/dotnet", "/usr/lib64/dotnet", "/snap/dotnet-sdk/current"],
            CandidateDirectories(variables, "/home/u", HostOS.Linux, Architecture.X64));
    }

    [Fact]
    public void MacOS_candidates_include_homebrew()
    {
        var candidates = CandidateDirectories(Variables(), "/Users/u", HostOS.MacOS, Architecture.Arm64).ToList();

        Assert.Equal(["/Users/u/.dotnet", "/usr/local/share/dotnet", "/opt/homebrew/opt/dotnet/libexec", "/usr/local/opt/dotnet/libexec"], candidates);
    }

    [Theory]
    [InlineData("Microsoft.AspNetCore.App 10.0.1 [C:\\Program Files\\dotnet\\shared\\Microsoft.AspNetCore.App]\r\nMicrosoft.NETCore.App 10.0.1 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\r\n", "C:\\Program Files\\dotnet")]
    [InlineData("Microsoft.NETCore.App 10.0.1 [/home/u/.local/share/mise/installs/dotnet/10.0.100/shared/Microsoft.NETCore.App]\n", "/home/u/.local/share/mise/installs/dotnet/10.0.100")]
    [InlineData("", null)]
    [InlineData("Microsoft.WindowsDesktop.App 10.0.1 [C:\\dotnet\\shared\\Microsoft.WindowsDesktop.App]", null)]
    [InlineData("Microsoft.NETCore.App 10.0.1 no brackets", null)]
    public void The_root_comes_from_the_netcore_line_of_list_runtimes(string output, string? expected)
    {
        Assert.Equal(expected, RootFromListRuntimes(output));
    }

    static MemoryStream Pe(ushort machine)
    {
        var bytes = new byte[0x90];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), 0x80);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x84), machine);
        return new MemoryStream(bytes);
    }

    static MemoryStream Header(ReadOnlySpan<byte> magic, int offset, uint value, bool word)
    {
        var bytes = new byte[64];
        magic.CopyTo(bytes);
        if (word)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), (ushort)value);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
        return new MemoryStream(bytes);
    }

    [Fact]
    public void The_architecture_comes_from_the_executable_header()
    {
        Assert.Equal(Architecture.X64, ReadArchitecture(Pe(0x8664)));
        Assert.Equal(Architecture.Arm64, ReadArchitecture(Pe(0xAA64)));
        Assert.Equal(Architecture.X86, ReadArchitecture(Pe(0x014C)));
        Assert.Equal(Architecture.X64, ReadArchitecture(Header("\u007FELF"u8, 0x12, 0x3E, word: true)));
        Assert.Equal(Architecture.Arm64, ReadArchitecture(Header("\u007FELF"u8, 0x12, 0xB7, word: true)));
        Assert.Equal(Architecture.Arm64, ReadArchitecture(Header([0xCF, 0xFA, 0xED, 0xFE], 4, 0x0100000C, word: false)));
        // A universal Mach-O runs on both; a short or unknown file says nothing.
        Assert.Null(ReadArchitecture(Header([0xCA, 0xFE, 0xBA, 0xBE], 4, 2, word: false)));
        Assert.Null(ReadArchitecture(new MemoryStream([(byte)'M', (byte)'Z'])));
        Assert.Null(ReadArchitecture(new MemoryStream(new byte[64])));
    }

    [Fact]
    public void The_running_dotnet_is_found_and_has_the_machine_architecture()
    {
        var current = Current();
        Assert.NotNull(current);
        Assert.Equal(MachineArchitecture(), ReadArchitecture(current.MuxerPath));

        var search = Find(install => install.Sdks.Count > 0);
        Assert.NotNull(search.Install);
        Assert.NotEmpty(search.Install.Sdks);
    }

    const string LauncherShim = "@echo off\r\n\"%~dp0.store\\stride.launcher\\7.0.0\\stride.launcher.win-x64\\7.0.0\\tools\\net10.0\\win-x64\\Stride.Launcher.exe\" %*\r\n";

    [Fact]
    public void The_shim_gives_the_store_executable()
    {
        // The path in a command file has '\', which only Windows reads as a separator; off Windows, the command is a link.
        if (!OperatingSystem.IsWindows())
            return;
        var tools = Path.Combine(Path.GetTempPath(), "tools");

        Assert.Equal(
            Path.Combine(tools, ".store", "stride.launcher", "7.0.0", "stride.launcher.win-x64", "7.0.0", "tools", "net10.0", "win-x64", "Stride.Launcher.exe"),
            ToolShim.ParseTarget(LauncherShim, tools));
    }

    [Theory]
    [InlineData("@echo off\r\n\"%~dp0.store\\x\\%OTHER%\\a.exe\" %*\r\n")]
    [InlineData("@echo off\r\n\"%~dp0.store\\x\\a.dll\" %*\r\n")]
    [InlineData("@echo off\r\n\"C:\\elsewhere\\a.exe\" %*\r\n")]
    [InlineData("@echo off\r\n\"%~dp0.store\\x\\a.exe\"\r\n")]
    [InlineData("@echo off\r\ndel /q *\r\n\"%~dp0.store\\x\\a.exe\" %*\r\n")]
    [InlineData("")]
    public void A_shim_that_dotnet_tool_does_not_write_is_not_read(string text)
    {
        Assert.Null(ToolShim.ParseTarget(text, Path.GetTempPath()));
    }

    [Fact]
    public void Find_says_whether_the_shim_and_its_executable_are_there()
    {
        using var temp = new TempDirectory();
        Assert.Equal(ShimState.NoShim, ToolShim.Find(ToolShim.LauncherCommand, temp.Path, windows: true).State);

        File.WriteAllText(Path.Combine(temp.Path, "stride-launcher.cmd"), LauncherShim);
        var missing = ToolShim.Find(ToolShim.LauncherCommand, temp.Path, windows: true);
        Assert.Equal(ShimState.ExecutableMissing, missing.State);

        Directory.CreateDirectory(Path.GetDirectoryName(missing.ExecutablePath)!);
        File.WriteAllBytes(missing.ExecutablePath!, []);
        Assert.Equal(new ShimLookup(ShimState.Found, Path.Combine(temp.Path, "stride-launcher.cmd"), missing.ExecutablePath), ToolShim.Find(ToolShim.LauncherCommand, temp.Path, windows: true));

        File.WriteAllText(Path.Combine(temp.Path, "stride-launcher.cmd"), "@echo off\r\nstart something\r\n");
        Assert.Equal(ShimState.Unrecognized, ToolShim.Find(ToolShim.LauncherCommand, temp.Path, windows: true).State);
    }

    [Fact]
    public void Off_windows_the_command_links_to_the_store_executable()
    {
        using var temp = new TempDirectory();
        var command = Path.Combine(temp.Path, "stride-launcher");
        Assert.Equal(new ShimLookup(ShimState.NoShim, command, null), ToolShim.Find(ToolShim.LauncherCommand, temp.Path, windows: false));

        File.WriteAllBytes(command, []);
        Assert.Equal(new ShimLookup(ShimState.Unrecognized, command, null), ToolShim.Find(ToolShim.LauncherCommand, temp.Path, windows: false));

        // Creating a link on Windows needs developer mode or administrator rights.
        if (OperatingSystem.IsWindows())
            return;
        File.Delete(command);
        var executable = Path.Combine(temp.Path, ".store", "stride.launcher", "7.0.0", "Stride.Launcher");
        File.CreateSymbolicLink(command, executable);
        Assert.Equal(new ShimLookup(ShimState.ExecutableMissing, command, executable), ToolShim.Find(ToolShim.LauncherCommand, temp.Path, windows: false));

        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllBytes(executable, []);
        Assert.Equal(new ShimLookup(ShimState.Found, command, executable), ToolShim.Find(ToolShim.LauncherCommand, temp.Path, windows: false));
    }

    [Fact]
    public void The_tools_folder_moves_with_dotnet_cli_home()
    {
        Assert.Equal(Path.Combine(@"D:\cli", ".dotnet", "tools"), ToolShim.ToolsDirectory(Variables(("DOTNET_CLI_HOME", @"D:\cli")), @"C:\Users\u"));
        Assert.Equal(Path.Combine(@"C:\Users\u", ".dotnet", "tools"), ToolShim.ToolsDirectory(Variables(), @"C:\Users\u"));
    }

    [Fact]
    public void The_update_line_gives_its_rules_and_skips_unknown_words()
    {
        var line = UpdateLine.Parse("Stride launcher\r\nupdate: checkpoint future-rule=1 requires-dotnet=11 reinstall-below=6.0.1 setup=https://example.com/s.msi\r\nforce-reinstall: 5.0.1 x");

        Assert.Equal(new UpdateLine(true, 11), line);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no rules here")]
    [InlineData(" update: checkpoint")]
    [InlineData("update: requires-dotnet=eleven requires-dotnet= setup=")]
    public void Without_a_valid_rule_nothing_is_set(string? description)
    {
        Assert.Equal(new UpdateLine(false, null), UpdateLine.Parse(description));
    }

    [Fact]
    public void Only_the_first_update_line_counts()
    {
        Assert.Equal(new UpdateLine(false, 10), UpdateLine.Parse("update: requires-dotnet=10\nupdate: checkpoint requires-dotnet=11"));
    }

    [Fact]
    public void The_tool_list_is_read_from_its_json()
    {
        var tools = DotNetTool.ParseList("""
            Welcome to .NET!
            {"version":1,"data":[{"packageId":"stride.launcher","version":"7.0.0","commands":["stride-launcher"]},{"packageId":"broken"}]}
            """);

        Assert.NotNull(tools);
        var tool = Assert.Single(tools);
        Assert.Equal(("stride.launcher", "7.0.0"), (tool.PackageId, tool.Version));
        Assert.Equal(["stride-launcher"], tool.Commands);
        Assert.Null(DotNetTool.ParseList("Une erreur s'est produite."));
        Assert.Null(DotNetTool.ParseList("{\"version\":1}"));
    }

    [Fact]
    public void Tool_commands_run_from_a_folder_of_their_own_with_nuget_org_alone()
    {
        using var temp = new TempDirectory();
        var tool = new DotNetTool(new DotNetInstall("root", "root/dotnet", new Dictionary<string, IReadOnlyList<DotNetVersion>>(), []), dataDirectory: temp.Path);

        var neutral = tool.StartInfo(["tool", "update", "--global", "stride.launcher"], nuGetOrgOnly: true);
        var user = tool.StartInfo(["tool", "update", "--global", "stride.launcher"], nuGetOrgOnly: false);

        Assert.Equal(Path.Combine(temp.Path, "dotnet-tool"), neutral.WorkingDirectory);
        Assert.True(File.Exists(Path.Combine(neutral.WorkingDirectory, "global.json")));
        Assert.Equal(["tool", "update", "--global", "stride.launcher", "--configfile", Path.Combine(temp.Path, "dotnet-tool-config", "nuget.config")], neutral.ArgumentList);
        Assert.Contains(DotNetTool.NuGetOrg, File.ReadAllText(neutral.ArgumentList[^1]));
        Assert.Equal(["tool", "update", "--global", "stride.launcher"], user.ArgumentList);
        Assert.Equal("1", neutral.Environment["DOTNET_NOLOGO"]);
        Assert.True(neutral.CreateNoWindow);
        // DotNetInstall.HasUsableSdk counts no preview: the SDK that runs the commands must not be one either.
        using var globalJson = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(neutral.WorkingDirectory, "global.json")));
        Assert.False(globalJson.RootElement.GetProperty("sdk").GetProperty("allowPrerelease").GetBoolean());
    }

    [Fact]
    public void A_tool_moved_aside_is_put_back_in_place_of_a_failed_install()
    {
        using var temp = new TempDirectory();
        var (store, shim) = FakeTool(temp.Path, "old");

        var backup = ToolBackup.MoveAside(temp.Path, "Stride.Launcher", shim);
        Assert.False(Directory.Exists(store));
        Assert.False(File.Exists(shim));

        // What a failed install leaves: part of a store, no command.
        Directory.CreateDirectory(Path.Combine(store, "7.1.0"));
        backup.Restore();

        Assert.Equal("old", File.ReadAllText(Path.Combine(store, "7.0.0", "Stride.Launcher.dll")));
        Assert.False(Directory.Exists(Path.Combine(store, "7.1.0")));
        Assert.Equal("old command", File.ReadAllText(shim));
        Assert.False(Directory.Exists(ToolBackup.BackupDirectory(temp.Path)));
    }

    [Fact]
    public void A_tool_moved_aside_replaces_an_older_backup_and_is_discarded_after_the_install()
    {
        using var temp = new TempDirectory();
        var (_, shim) = FakeTool(temp.Path, "first");
        ToolBackup.MoveAside(temp.Path, "Stride.Launcher", shim);
        var (_, shim2) = FakeTool(temp.Path, "second");

        var backup = ToolBackup.MoveAside(temp.Path, "Stride.Launcher", shim2);
        Assert.Equal("second", File.ReadAllText(Path.Combine(ToolBackup.BackupDirectory(temp.Path), "store", "7.0.0", "Stride.Launcher.dll")));

        backup.Discard();
        Assert.False(Directory.Exists(ToolBackup.BackupDirectory(temp.Path)));
    }

    [Fact]
    public void An_update_runs_while_its_script_lives_and_for_half_an_hour_at_most()
    {
        using var temp = new TempDirectory();
        var started = Path.Combine(temp.Path, "started");
        var now = DateTime.UtcNow;
        bool Running(string content, TimeSpan age, bool scriptLives)
        {
            File.WriteAllText(started, content);
            File.SetLastWriteTimeUtc(started, now - age);
            return ToolUpdateState.IsRunning(started, now, _ => scriptLives);
        }

        Assert.False(ToolUpdateState.IsRunning(started, now, _ => true));
        Assert.True(Running("1234", TimeSpan.FromMinutes(1), scriptLives: true));
        Assert.False(Running("1234", TimeSpan.FromMinutes(1), scriptLives: false));
        // The Windows script, before the launcher wrote its process ID.
        Assert.True(Running("", TimeSpan.FromSeconds(1), scriptLives: false));
        Assert.False(Running("", TimeSpan.FromMinutes(31), scriptLives: true));
        Assert.False(Running("1234", TimeSpan.FromMinutes(31), scriptLives: true));
    }

    static (string Store, string Shim) FakeTool(string toolsDirectory, string content)
    {
        var store = Path.Combine(toolsDirectory, ".store", "stride.launcher");
        Directory.CreateDirectory(Path.Combine(store, "7.0.0"));
        File.WriteAllText(Path.Combine(store, "7.0.0", "Stride.Launcher.dll"), content);
        var shim = Path.Combine(toolsDirectory, "stride-launcher.cmd");
        File.WriteAllText(shim, content + " command");
        return (store, shim);
    }

    [Fact]
    public async Task A_global_json_above_the_tool_folder_does_not_get_in_the_way()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "global.json"), """{ "sdk": { "version": "1.0.100" } }""");
        var tool = new DotNetTool(Current()!, dataDirectory: Path.Combine(temp.Path, "data"));

        Assert.NotNull(await tool.ListAsync());
    }

    const string ReleasesIndex = """
        {
          "releases-index": [
            { "channel-version": "11.0", "latest-sdk": "11.0.100", "releases.json": "https://example.com/11.0/releases.json" },
            { "channel-version": "10.0", "latest-sdk": "10.0.404", "releases.json": "https://example.com/10.0/releases.json" }
          ]
        }
        """;

    const string Releases = """
        {
          "channel-version": "10.0",
          "latest-sdk": "10.0.404",
          "releases": [
            {
              "release-version": "10.0.15",
              "sdk": { "version": "10.0.404" },
              "sdks": [
                { "version": "10.0.404", "files": [
                  { "name": "dotnet-sdk-win-x64.zip", "rid": "win-x64", "url": "https://example.com/sdk.zip", "hash": "aa" },
                  { "name": "dotnet-sdk-win-arm64.exe", "rid": "win-arm64", "url": "https://example.com/sdk-arm64.exe", "hash": "bb" },
                  { "name": "dotnet-sdk-win-x64.exe", "rid": "win-x64", "url": "https://example.com/sdk-x64.exe", "hash": "cc" }
                ] },
                { "version": "10.0.115", "files": [
                  { "name": "dotnet-sdk-win-x64.exe", "rid": "win-x64", "url": "https://example.com/old.exe", "hash": "dd" }
                ] }
              ]
            }
          ]
        }
        """;

    [Fact]
    public void The_sdk_installer_is_the_latest_of_the_channel_for_the_machine()
    {
        Assert.Equal("https://example.com/10.0/releases.json", DotNetSdkInstaller.ChannelReleasesUrl(ReleasesIndex, "10.0"));
        Assert.Null(DotNetSdkInstaller.ChannelReleasesUrl(ReleasesIndex, "9.0"));
        Assert.Equal(new SdkDownload("10.0.404", "https://example.com/sdk-x64.exe", "cc", Architecture.X64), DotNetSdkInstaller.LatestSdk(Releases, Architecture.X64));
        Assert.Equal(new SdkDownload("10.0.404", "https://example.com/sdk-arm64.exe", "bb", Architecture.Arm64), DotNetSdkInstaller.LatestSdk(Releases, Architecture.Arm64));
        Assert.Null(DotNetSdkInstaller.LatestSdk(Releases, Architecture.X86));
    }

    [Fact]
    public void The_installer_exit_code_says_how_it_ended()
    {
        Assert.Equal(SdkInstallOutcome.Installed, DotNetSdkInstaller.Classify(0));
        Assert.Equal(SdkInstallOutcome.RebootRequired, DotNetSdkInstaller.Classify(3010));
        Assert.Equal(SdkInstallOutcome.Cancelled, DotNetSdkInstaller.Classify(1602));
        Assert.Equal(SdkInstallOutcome.Cancelled, DotNetSdkInstaller.Classify(1223));
        Assert.Equal(SdkInstallOutcome.Cancelled, DotNetSdkInstaller.Classify(unchecked((int)0x800704C7)));
        Assert.Equal(SdkInstallOutcome.Failed, DotNetSdkInstaller.Classify(1603));
    }

    [Fact]
    public void A_started_tool_gets_only_the_root_variable_of_the_install_architecture()
    {
        using var temp = new TempDirectory();
        var muxer = Path.Combine(temp.Path, "dotnet.exe");
        File.WriteAllBytes(muxer, Pe(0x8664).ToArray());
        var install = new DotNetInstall(temp.Path, muxer, new Dictionary<string, IReadOnlyList<DotNetVersion>>(), []);

        Assert.Equal([new KeyValuePair<string, string>("DOTNET_ROOT_X64", temp.Path)], install.RootVariables());

        // An unreadable muxer counts as the machine's architecture.
        var unknown = new DotNetInstall(@"D:\dotnet", @"D:\dotnet\dotnet.exe", new Dictionary<string, IReadOnlyList<DotNetVersion>>(), []);
        var startInfo = new System.Diagnostics.ProcessStartInfo("tool.exe");
        var inherited = startInfo.Environment.TryGetValue("DOTNET_ROOT", out var value) ? value : null;
        unknown.SetRootVariables(startInfo);
        Assert.Equal(@"D:\dotnet", startInfo.Environment["DOTNET_ROOT_" + MachineArchitecture().ToString().ToUpperInvariant()]);
        Assert.Equal(inherited, startInfo.Environment.TryGetValue("DOTNET_ROOT", out value) ? value : null);
    }

    [Fact]
    public void The_log_appends_lines_and_moves_a_large_file_aside()
    {
        using var temp = new TempDirectory();
        var log = new StrideLog("test", temp.Path);
        log.Write("first\nsecond");
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} \[\d+\] first\n    second\n$", File.ReadAllText(log.Path));

        File.WriteAllBytes(log.Path, new byte[1024 * 1024 + 1]);
        log = new StrideLog("test", temp.Path);
        log.Write("after");
        Assert.True(File.Exists(Path.Combine(temp.Path, "test.1.log")));
        Assert.EndsWith("after\n", File.ReadAllText(log.Path));
    }
}

public class StartHandshakeTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "stride-env-tests-" + Guid.NewGuid().ToString("N"));
    readonly string previousDirectory = StartHandshake.Directory;

    public StartHandshakeTests() => StartHandshake.Directory = directory;

    public void Dispose()
    {
        StartHandshake.Directory = previousDirectory;
        Environment.SetEnvironmentVariable(StartHandshake.TokenVariable, null);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);

    [Fact]
    public async Task The_start_succeeds_when_the_launcher_deletes_the_token()
    {
        var token = StartHandshake.CreateToken();
        Environment.SetEnvironmentVariable(StartHandshake.TokenVariable, token);

        var wait = StartHandshake.WaitAsync(token, () => null, TimeSpan.FromSeconds(10), pollInterval: Poll);
        StartHandshake.SignalStarted();

        Assert.Equal(new StartResult(StartOutcome.Started), await wait);
        Assert.Null(Environment.GetEnvironmentVariable(StartHandshake.TokenVariable));
    }

    [Fact]
    public async Task A_launcher_that_exits_with_the_token_still_there_failed()
    {
        var token = StartHandshake.CreateToken();

        Assert.Equal(new StartResult(StartOutcome.Exited, 3), await StartHandshake.WaitAsync(token, () => 3, TimeSpan.FromSeconds(10), pollInterval: Poll));
    }

    [Fact]
    public async Task A_launcher_that_never_shows_its_window_times_out()
    {
        var token = StartHandshake.CreateToken();

        Assert.Equal(new StartResult(StartOutcome.TimedOut), await StartHandshake.WaitAsync(token, () => null, TimeSpan.FromMilliseconds(50), pollInterval: Poll));
    }

    [Fact]
    public void Failed_starts_are_counted_until_the_next_good_one()
    {
        Assert.Equal(1, StartHandshake.RecordFailedStart());
        Assert.Equal(2, StartHandshake.RecordFailedStart());

        StartHandshake.SignalStarted();

        Assert.Equal(0, StartHandshake.ReadFailures());
    }

    [Fact]
    public void Only_a_token_of_the_start_folder_is_deleted()
    {
        var other = Path.Combine(directory, "..", Guid.NewGuid().ToString("N") + ".token");
        File.WriteAllBytes(other, []);
        try
        {
            Environment.SetEnvironmentVariable(StartHandshake.TokenVariable, other);
            StartHandshake.SignalStarted();
            Assert.True(File.Exists(other));
            Assert.False(StartHandshake.IsToken(Path.Combine(directory, "file.txt")));
        }
        finally
        {
            File.Delete(other);
        }
    }
}

file sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "stride-env-tests-" + Guid.NewGuid().ToString("N"));

    public TempDirectory() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A process of the test may still hold a file: the temp folder keeps it.
        }
    }
}
