// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Diagnostics;
using System.Text;
using Xunit;

namespace Stride.CrashReport.Tests;

/// <summary>
/// Pins the native-crash capture truth table by crashing a probe process per exception class and asserting
/// what got captured. The capture depends on runtime internals (corrupted-state fast-fail, vectored handler
/// ordering, the managed null-check range), so a .NET upgrade can silently change it — these tests turn that
/// into a red build. Expectations are per-platform: native capture is Windows-only today and the rows flip
/// as Linux/macOS support lands.
/// </summary>
public class CrashCaptureTests
{
    public static TheoryData<string, bool, bool, bool, bool> Cases()
    {
        var windows = OperatingSystem.IsWindows();
        var data = new TheoryData<string, bool, bool, bool, bool>
        {
            // mode, expectExitZero, expectDump, expectMarker, expectExceptionStream
            { "managedthrow", true, false, false, false },    // ordinary throw/catch must be untouched
            { "managednull", true, false, false, false },     // managed hardware null-check must stay a catchable NRE
            { "av", false, windows, windows, true },          // wild-pointer native AV: the core capture, tagged
            { "nullnative", false, windows, windows, true },  // native null deref: needs the instruction-based filter
            { "stackoverflow", false, false, false, false },  // known in-process gap: no dump, but must terminate
        };
        if (windows)
            data.Add("raise", false, true, true, false);      // FirstChance leg: dump, but no raw fault context to tag
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void HandlerCapturesExpectedCrashClasses(string mode, bool expectExitZero, bool expectDump, bool expectMarker, bool expectExceptionStream)
    {
        var dir = CreateWorkDirectory(mode);
        try
        {
            var (exitCode, timedOut, output) = RunProbe(dir, mode, extraEnvironment: null);

            Assert.False(timedOut, $"probe must terminate, not hang (mode={mode}, output: {output})");
            Assert.Equal(expectExitZero, exitCode == 0);
            var dumps = Directory.GetFiles(dir, "*.dmp");
            Assert.Equal(expectDump, dumps.Length > 0);
            var markerPath = Path.Combine(dir, "callback-marker.txt");
            Assert.Equal(expectMarker, File.Exists(markerPath));
            if (dumps.Length > 0)
                Assert.Equal(expectExceptionStream, HasExceptionStream(dumps[0]));
            // The vectored-handler path resolves the faulting frame (module+0x<rva>) from the exception record;
            // the FirstChance/SEH path (raise) has no record, so no frame — the same split as the exception stream.
            if (File.Exists(markerPath))
            {
                var markerFrame = File.ReadAllLines(markerPath).ElementAtOrDefault(1) ?? "";
                Assert.Equal(expectExceptionStream, markerFrame.Contains("+0x"));
                // Post-mortem parse of the dump must recover the same faulting frame the live handler wrote. This is
                // the Linux/macOS signature path (there createdump leaves only the dump, with no live computation),
                // validated here on Windows against the vectored handler's live value.
                if (expectExceptionStream && dumps.Length > 0)
                    Assert.Equal(markerFrame, NativeCrashReporting.FaultingFrameFromDump(dumps[0]));
            }
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // Stream type 6 = ExceptionStream, the record that makes a debugger auto-select the faulting thread.
    private static bool HasExceptionStream(string dumpPath) => StreamRva(File.ReadAllBytes(dumpPath), 6) >= 0;

    // MiscInfoStream (type 15): MINIDUMP_MISC_INFO { SizeOfInfo, Flags1, ProcessId, ... }.
    private static int DumpProcessId(string dumpPath)
    {
        var bytes = File.ReadAllBytes(dumpPath);
        var rva = StreamRva(bytes, 15);
        Assert.True(rva >= 0, "the dump has no misc info stream");
        return BitConverter.ToInt32(bytes, rva + 8);
    }

    // The profile path anywhere in the file, ASCII or UTF-16, any case.
    private static bool ContainsProfilePath(string path)
    {
        var profile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrEmpty(profile))
            return false;
        var bytes = File.ReadAllBytes(path);
        return ContainsIgnoreCase(bytes, profile, 1) || ContainsIgnoreCase(bytes, profile, 2);
    }

    private static bool ContainsIgnoreCase(byte[] bytes, string text, int stride)
    {
        for (int i = 0; i + text.Length * stride <= bytes.Length; i++)
        {
            int j = 0;
            while (j < text.Length && (stride == 1 || bytes[i + j * stride + 1] == 0)
                && char.ToLowerInvariant((char)bytes[i + j * stride]) == char.ToLowerInvariant(text[j]))
                j++;
            if (j == text.Length)
                return true;
        }
        return false;
    }

    // Minidump stream directory scan: the RVA of the first stream of that type, or -1.
    private static int StreamRva(byte[] bytes, uint streamType)
    {
        Assert.Equal("MDMP"u8.ToArray(), bytes[..4]);
        var streamCount = BitConverter.ToInt32(bytes, 8);
        var directoryRva = BitConverter.ToInt32(bytes, 12);
        for (int i = 0; i < streamCount; i++)
            if (BitConverter.ToUInt32(bytes, directoryRva + i * 12) == streamType)
                return BitConverter.ToInt32(bytes, directoryRva + i * 12 + 8);
        return -1;
    }

    [Fact]
    public void ReporterDumpsTheCallingProcess()
    {
        // The hosts' managed crash (GameStudio, the asset compiler's full dump): the process is alive but can't dump
        // itself safely, so the reporter writes the dump from outside while it waits.
        if (!OperatingSystem.IsWindows())
            return; // MiniDumpWriteDump is Windows-only

        var dir = CreateWorkDirectory("dumpself");
        try
        {
            var (exitCode, timedOut, output) = RunProbe(dir, "dumpself", extraEnvironment: null);

            Assert.False(timedOut, $"probe must terminate, not hang (output: {output})");
            Assert.True(exitCode == 0, $"the reporter must write the dump (exit {exitCode}, output: {output})");
            var path = Path.Combine(dir, "self.dmp");
            Assert.Equal(int.Parse(output.Split('\n')[0].Trim()), DumpProcessId(path));
            Assert.False(HasExceptionStream(path));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void ScrubsHomeAndUserOutsideWindows()
    {
        // Linux and macOS have HOME and USER, not USERPROFILE and USERNAME: the probe runs with only those.
        var dir = CreateWorkDirectory("scrub");
        try
        {
            File.WriteAllText(Path.Combine(dir, "report.txt"), "at Game.Run() in /home/alice/project/Game.cs\nat Lib.Load() in /mnt/c/Users/alice/Lib.cs\nuser alice, malice\n");
            // A minidump with one memory range: the path in ASCII, then in UTF-16 the path in another case, the name in
            // another users' root, as a word, and as an environment entry.
            var data = Encoding.ASCII.GetBytes("/home/alice/project/Game.so\0").Concat(Encoding.Unicode.GetBytes("/HOME/ALICE C:\\Users\\alice\\x alice USER=alice\0")).ToArray();
            var dump = new byte[64 + data.Length];
            "MDMP"u8.CopyTo(dump);
            BitConverter.TryWriteBytes(dump.AsSpan(8), 1);        // one stream
            BitConverter.TryWriteBytes(dump.AsSpan(12), 32);      // stream directory
            BitConverter.TryWriteBytes(dump.AsSpan(32), 5);       // MemoryListStream
            BitConverter.TryWriteBytes(dump.AsSpan(36), 20);
            BitConverter.TryWriteBytes(dump.AsSpan(40), 44);
            BitConverter.TryWriteBytes(dump.AsSpan(44), 1);       // one range
            BitConverter.TryWriteBytes(dump.AsSpan(56), data.Length);
            BitConverter.TryWriteBytes(dump.AsSpan(60), 64);
            data.CopyTo(dump, 64);
            var dumpPath = Path.Combine(dir, "scrub.dmp");
            File.WriteAllBytes(dumpPath, dump);

            var (exitCode, timedOut, output) = RunProbe(dir, "scrub", new Dictionary<string, string?>
            {
                ["USERPROFILE"] = null, ["USERNAME"] = null, ["HOME"] = "/home/alice", ["USER"] = "alice",
            });

            Assert.False(timedOut, $"probe must terminate, not hang (output: {output})");
            Assert.True(exitCode == 0, $"the dump must be scrubbed (exit {exitCode}, output: {output})");
            Assert.Equal("at Game.Run() in %USERPROFILE%/project/Game.cs\nat Lib.Load() in /mnt/c/Users/%USERNAME%/Lib.cs\nuser alice, malice\n", output);
            var expected = Encoding.ASCII.GetBytes("xxxxxxxxxxx/project/Game.so\0").Concat(Encoding.Unicode.GetBytes("xxxxxxxxxxx C:\\Users\\xxxxx\\x alice USER=xxxxx\0")).ToArray();
            Assert.Equal(expected, File.ReadAllBytes(dumpPath)[64..]);

            // HOME=/ (some services) is not a home folder to mask: it would mask every path.
            (exitCode, timedOut, output) = RunProbe(dir, "scrub", new Dictionary<string, string?>
            {
                ["USERPROFILE"] = null, ["USERNAME"] = null, ["HOME"] = "/", ["USER"] = null,
            });
            Assert.True(exitCode == 0 && !timedOut, $"exit {exitCode}, output: {output}");
            Assert.Equal("at Game.Run() in /home/alice/project/Game.cs\nat Lib.Load() in /mnt/c/Users/alice/Lib.cs\nuser alice, malice\n", output);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void NativeCrashLandsInStoreAsStoredCrash()
    {
        var dir = CreateWorkDirectory("store");
        try
        {
            var (exitCode, timedOut, output) = RunProbe(dir, "store",
                extraEnvironment: new Dictionary<string, string?> { ["STRIDE_CRASH_DIR"] = dir });

            Assert.False(timedOut, $"probe must terminate, not hang (output: {output})");
            Assert.NotEqual(0, exitCode);

            var appDir = Path.Combine(dir, "testprobe");
            if (!OperatingSystem.IsWindows())
            {
                // Native capture is a no-op off Windows today; this row flips when the monitor lands.
                Assert.False(Directory.Exists(appDir) && Directory.EnumerateFiles(appDir, "*", SearchOption.AllDirectories).Any());
                return;
            }

            // The files tell how far the reporter got: native-<pid>.dmp is a dump whose report was not written.
            var files = Directory.GetFiles(appDir, "*", SearchOption.AllDirectories).Select(path => $"{Path.GetFileName(path)} ({new FileInfo(path).Length} bytes)");
            var jsonFiles = Directory.GetFiles(appDir, "crash-*.json", SearchOption.AllDirectories);
            Assert.True(jsonFiles.Length == 1, $"the store must hold one crash (files: [{string.Join(", ", files)}], output: {output})");
            var json = jsonFiles[0];
            var crash = StoredCrash.FromJson(File.ReadAllText(json));
            Assert.Equal("TestProbe", crash.Application);
            Assert.StartsWith("NativeCrash|", crash.Signature);
            Assert.False(string.IsNullOrEmpty(crash.DumpFileName));
            var dumpPath = Path.Combine(Path.GetDirectoryName(json)!, crash.DumpFileName);
            Assert.True(File.Exists(dumpPath), "the dump referenced by the crash must exist");
            // The triage dump may be sent and the window says the user name and home path are stripped: the probe put
            // its profile path on the faulting thread's stack, so the capture must have scrubbed it.
            Assert.False(ContainsProfilePath(dumpPath), "the stored native-crash dump must be scrubbed of the profile path");

            // The reporter walks the dump (ClrMD) so a native crash reports the crashing thread's managed stack,
            // not just a message: a synthetic exception with frames, and the crashed thread flagged.
            var exception = Assert.Single(crash.Exceptions);
            Assert.Equal("NativeCrash", exception.Type);
            Assert.NotNull(crash.CrashedThreadId);
            // At least one frame carries a module — a managed frame the walk symbolicated locally (the synthetic
            // native fault frame has none), proving the stack came from the walk and not just the bare message.
            Assert.Contains(exception.Frames, frame => !string.IsNullOrEmpty(frame.Module));
            // #3: identical native crashes must dedup. The signature is the managed fault site the walk resolved
            // (stable across builds, unlike a native module+0x<rva> that shifts with every rebuild); the native frame
            // is only the fallback when no managed frame could be symbolicated.
            var faultSite = exception.Frames.First(frame => !string.IsNullOrEmpty(frame.Module)).Function;
            Assert.Equal("NativeCrash|" + faultSite, crash.Signature);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void RecorderNotesFaultFrameAndBreadcrumbBesideTheDump()
    {
        // The asset compiler's Windows path: createdump writes the dump, the record-only handler writes the fault
        // frame (which createdump omits there) and what the faulting thread was building, for the adopt step.
        if (!OperatingSystem.IsWindows())
            return; // the recorder is a no-op elsewhere: the dump's exception stream carries the fault

        var dir = CreateWorkDirectory("record");
        try
        {
            var (exitCode, timedOut, output) = RunProbe(dir, "record", extraEnvironment: null);

            Assert.False(timedOut, $"probe must terminate, not hang (output: {output})");
            Assert.NotEqual(0, exitCode);
            var lines = File.ReadAllLines(Path.Combine(dir, "probe.dmp.frame"));
            Assert.Equal(2, lines.Length);
            Assert.Contains("+0x", lines[0]);
            Assert.Equal("probe.sdm3d (ModelAsset)\tModelAsset\t" + Path.Combine(dir, "probe.sdm3d"), lines[1]);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task TargetProcessDumpWithoutExceptionRecordIsPlainSnapshot()
    {
        // The reporter dumps a still-live host on demand after a *managed* crash: there is no native exception
        // record to carry, so the writer must accept a zero exception pointer and produce a dump with no exception
        // stream (a plain snapshot) instead of asking dbghelp to read address 0 in the target.
        // The target is a waiting probe, never the test host: a dump of the calling process deadlocks when another of
        // its threads holds a heap or loader lock.
        if (!OperatingSystem.IsWindows())
            return; // MiniDumpWriteDump is Windows-only

        var dir = CreateWorkDirectory("snapshot");
        var startInfo = CreateProbeStartInfo(dir, "wait");
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        using var process = Process.Start(startInfo)!;
        try
        {
            Assert.Equal("ready", await process.StandardOutput.ReadLineAsync().WaitAsync(ProbeTimeout));
            var path = Path.Combine(dir, "probe.dmp");
            Assert.True(MinidumpWriter.TryWriteTargetProcess(process.Id, 0, IntPtr.Zero, path, fullMemory: false));
            Assert.True(new FileInfo(path).Length > 0);
            Assert.False(HasExceptionStream(path));
            Assert.False(MinidumpWriter.TryWriteTargetProcess(Environment.ProcessId, 0, IntPtr.Zero, path, fullMemory: false), "a dump of the calling process must be refused");
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(ProbeTimeout))
                process.Kill(entireProcessTree: true);
            TryDelete(dir);
        }
    }

    // Between the 2 minutes a crashing process waits for the reporter and the 5 of CI's --blame-hang-timeout.
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(3);

    private static string CreateWorkDirectory(string mode)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"stride-crash-tests-{mode}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Runs the probe; a null value in <paramref name="extraEnvironment"/> removes that variable.</summary>
    private static (int ExitCode, bool TimedOut, string Output) RunProbe(string dir, string mode, Dictionary<string, string?>? extraEnvironment)
    {
        var startInfo = CreateProbeStartInfo(dir, mode);
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        // Deterministic environment: silent capture (no reporter spawn attempts), no runtime createdump
        // muddying the assertions (CI sets it globally), no reporter override leaking in.
        startInfo.Environment["STRIDE_CRASH_MODE"] = "save";
        startInfo.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        startInfo.Environment.Remove("STRIDE_CRASH_REPORTER");
        startInfo.Environment.Remove("STRIDE_CRASH_DIR");
        if (extraEnvironment != null)
            foreach (var (key, value) in extraEnvironment)
            {
                if (value is null)
                    startInfo.Environment.Remove(key);
                else
                    startInfo.Environment[key] = value;
            }

        using var process = Process.Start(startInfo)!;
        // Both pipes are read in the background: a blocking ReadToEnd only returns once the probe exits, so a hung
        // probe would hang the test run instead of hitting the timeout below.
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        var timedOut = !process.WaitForExit(ProbeTimeout);
        var diagnostics = "";
        if (timedOut)
        {
            diagnostics = DescribeHungProbe(process, mode);
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
        // A process the probe started could still hold the pipes open: don't wait on them forever either.
        Task.WaitAll([standardOutput, standardError], TimeSpan.FromSeconds(10));
        var output = (standardOutput.IsCompletedSuccessfully ? standardOutput.Result : "")
            + (standardError.IsCompletedSuccessfully ? standardError.Result : "")
            + diagnostics;
        return (process.ExitCode, timedOut, output);
    }

    // What a CI log needs to tell where a probe hung: a full dump of it (in STRIDE_TESTS_CRASH_DUMP_DIR, which CI
    // uploads) and the crash-handling processes still running beside it (a WER dialog or a stuck reporter).
    private static string DescribeHungProbe(Process process, string mode)
    {
        var text = "";
        if (OperatingSystem.IsWindows())
        {
            var dumpDirectory = Environment.GetEnvironmentVariable("STRIDE_TESTS_CRASH_DUMP_DIR") ?? Path.GetTempPath();
            Directory.CreateDirectory(dumpDirectory);
            var dumpPath = Path.Combine(dumpDirectory, $"hung-probe-{mode}-{process.Id}.dmp");
            text += MinidumpWriter.TryWriteTargetProcess(process.Id, 0, IntPtr.Zero, dumpPath, fullMemory: true)
                ? $"\nhung probe dump: {dumpPath}"
                : $"\nhung probe dump failed: {dumpPath}";
        }
        var related = new[] { "WerFault", "WerFaultSecure", "Stride.CrashReporter" }
            .SelectMany(name => Process.GetProcessesByName(name).Select(p => $"{name} ({p.Id})"));
        return text + $"\nrunning crash processes: {string.Join(", ", related)}";
    }

    private static ProcessStartInfo CreateProbeStartInfo(string dir, string mode)
    {
        var baseDirectory = AppContext.BaseDirectory;
        var apphost = Path.Combine(baseDirectory, OperatingSystem.IsWindows() ? "Stride.CrashReport.TestProbe.exe" : "Stride.CrashReport.TestProbe");
        if (File.Exists(apphost))
            return new ProcessStartInfo(apphost) { ArgumentList = { dir, mode } };

        // No apphost beside the tests: run the managed assembly through the dotnet host.
        var assembly = Path.Combine(baseDirectory, "Stride.CrashReport.TestProbe.dll");
        return new ProcessStartInfo("dotnet") { ArgumentList = { assembly, dir, mode } };
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}
