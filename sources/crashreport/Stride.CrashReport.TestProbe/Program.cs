// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Stride.CrashReport;

// Crash probe for Stride.CrashReport.Tests: most modes arm the crash capture and then die (or survive)
// in a specific way, so the test can assert the capture truth table per platform. The capture behavior
// depends on runtime internals (corrupted-state fast-fail, vectored handler ordering), so these probes
// exist to catch silent behavior changes on .NET upgrades.
//
// Usage: Stride.CrashReport.TestProbe <work-dir> <mode>

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: Stride.CrashReport.TestProbe <work-dir> <mode>");
    return 2;
}

var dir = args[0];
var mode = args[1];
var marker = Path.Combine(dir, "callback-marker.txt");

if (mode == "wait")
{
    // A live process for the on-demand dump test to snapshot, nothing armed: says it is ready, then waits for
    // stdin to close.
    Console.Out.WriteLine("ready");
    Console.Out.Flush();
    Console.In.ReadToEnd();
    return 0;
}

if (mode == "dumpself")
{
    // The hosts' managed-crash dump: this live process asks the reporter for a dump of itself, as it can't safely
    // write one itself. Prints its pid first, so the test can check whose dump it got.
    Console.Out.WriteLine(Environment.ProcessId);
    return NativeCrashReporting.TryDumpThisProcess(Path.Combine(dir, "self.dmp"), fullMemory: false) ? 0 : 4;
}

if (mode == "scrub")
{
    // The scrubbing in this process's environment (the test sets the user variables): prints report.txt scrubbed,
    // and scrubs scrub.dmp in place.
    Console.Out.Write(CrashReportAnonymizer.Scrub(File.ReadAllText(Path.Combine(dir, "report.txt"))));
    return MinidumpScrubber.ScrubOrDelete(Path.Combine(dir, "scrub.dmp")) ? 0 : 5;
}

if (mode == "record")
{
    // The asset compiler's record-only path: createdump (not armed here) would write the dump; the recorder
    // writes the fault frame and what the faulting thread was building beside it, then lets the fault run on.
    // The dialog is suppressed here so a dev box or CI runner can't hang on it.
    Trigger.SuppressCrashDialog();
    Stride.NativeCrashHandler.InstallFaultingFrameRecorder(Path.Combine(dir, "probe.dmp.frame"),
        () => "probe.sdm3d (ModelAsset)\tModelAsset\t" + Path.Combine(dir, "probe.sdm3d"));
    Trigger.NativeAccessViolation();
    Console.Error.WriteLine("probe: survived the AV (unexpected)");
    return 3;
}

if (mode == "store")
{
    // Integration path: the public API products call. STRIDE_CRASH_DIR points the store at the work dir.
    NativeCrashReporting.Install("TestProbe");
    // The profile path on the faulting thread's stack, as a real host's paths are: the stored dump must not carry it.
    var profile = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
    Span<char> onStack = stackalloc char[profile.Length];
    profile.CopyTo(onStack);
    Trigger.NativeAccessViolation();
    Console.Error.WriteLine($"probe: survived the AV (unexpected) {onStack.Length}");
    return 3;
}

// Handler-level paths: arm the same shared handler the products use, with a marker callback standing in
// for "spawn the reporter".
// Marker records the dump path and, on the second line, the faulting frame the handler resolved
// ("module+0x<rva>" for a real native fault via the vectored handler; empty for the FirstChance/SEH path).
Stride.NativeCrashHandler.InstallForReporting(dir, Stride.NativeCrashHandler.TriageDump,
    (dumpPath, faultingFrame) => File.WriteAllText(marker, dumpPath + "\n" + (faultingFrame ?? "")));

switch (mode)
{
    case "managedthrow":
        // Ordinary software exceptions must dispatch untouched while the handler is armed.
        for (int i = 0; i < 3; i++)
        {
            try { throw new InvalidOperationException("boom " + i); }
            catch (InvalidOperationException) { }
        }
        return 0;

    case "managednull":
        // A managed hardware null-check must stay a catchable NullReferenceException — the handler
        // observing it (or worse, dumping) is the regression class that once made these fatal.
        try
        {
            var s = Trigger.OpaqueNull(args);
            _ = s!.Length;
        }
        catch (NullReferenceException)
        {
            Console.Error.WriteLine("probe: caught NullReferenceException");
            return 0;
        }
        return 3;

    case "av":
        // Wild-pointer write inside native code: the classic importer/driver crash.
        Trigger.NativeAccessViolation();
        break;

    case "nullnative":
        // Native null dereference: faults below 64 KB but the faulting instruction is native — the
        // instruction-based filter must capture it (an address-only filter missed it).
        Trigger.NativeNullDereference();
        break;

    case "raise":
        // Native SEH exception surfacing as managed SEHException (Windows only): the FirstChanceException leg.
        Trigger.RaiseSehException();
        break;

    case "stackoverflow":
        // Known in-process gap: no dump possible, but the process must terminate (never hang).
        Trigger.StackOverflow(0);
        break;

    default:
        Console.Error.WriteLine($"unknown mode '{mode}'");
        return 2;
}

Console.Error.WriteLine("probe: survived the crash (unexpected)");
return 3;

internal static partial class Trigger
{
    [LibraryImport("ucrtbase.dll", EntryPoint = "memset")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr MemsetWindows(IntPtr dest, int c, IntPtr count);

    [LibraryImport("libc", EntryPoint = "memset")]
    private static partial IntPtr MemsetUnix(IntPtr dest, int c, IntPtr count);

    [LibraryImport("kernel32.dll")]
    private static partial void RaiseException(uint dwExceptionCode, uint dwExceptionFlags, uint nNumberOfArguments, IntPtr lpArguments);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetErrorMode(uint uMode);

    // SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX: no crash dialog for the record mode,
    // whose handler (unlike InstallForReporting) leaves the dialog alone.
    public static void SuppressCrashDialog()
    {
        if (OperatingSystem.IsWindows())
            SetErrorMode(0x0001 | 0x0002 | 0x8000);
    }

    private static IntPtr Memset(IntPtr dest, int c, IntPtr count)
        => OperatingSystem.IsWindows() ? MemsetWindows(dest, c, count) : MemsetUnix(dest, c, count);

    // A write to a high unmapped address, faulting with the instruction pointer inside libc/ucrtbase.
    public static void NativeAccessViolation() => Memset(unchecked((IntPtr)0x00007FFFDEADBEEF), 0, 64);

    // A write to address 0 from native code.
    public static void NativeNullDereference() => Memset(IntPtr.Zero, 0, 64);

    public static void RaiseSehException() => RaiseException(0xE0000001, 0, 0, IntPtr.Zero);

    // Null the JIT cannot see through, so the null-check is a hardware fault, not a software throw.
    public static string? OpaqueNull(string[] args) => args.Length > 99 ? "x" : null;

    public static int StackOverflow(int depth)
    {
        // The span keeps frames fat (fast overflow) and the return value defeats tail-call optimization.
        Span<byte> pad = stackalloc byte[1024];
        pad[0] = (byte)depth;
        return StackOverflow(depth + 1) + pad[0];
    }
}
