// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.CrashReport;

/// <summary>
/// Handles a fatal managed crash of a desktop host such as Game Studio, as <see cref="CrashPolicy"/> decides.
/// </summary>
public static class HostCrashReporting
{
    /// <summary>
    /// Scrubs the report, then ignores, saves or sends it, or saves it and opens the reporter on it and waits until the user closes it.
    /// </summary>
    /// <remarks>Call it on the crashing thread, before the process exits: the reporter takes a dump of this process while it waits.</remarks>
    public static void Report(CrashReportData report, Exception exception, string application, string version,
        IReadOnlyList<StoredThread> threads, int threadId, string threadName)
    {
        CrashReportAnonymizer.Scrub(report);

        // Unattended sessions (CI editor tests, remote/service sessions) must not block on a dialog;
        // STRIDE_CRASH_MODE=save/send/off are explicit overrides. Only the interactive case shows a window.
        switch (CrashPolicy.ResolveAction())
        {
            case CrashAction.Ignore:
                return;
            case CrashAction.Save:
                SaveToStore(report, exception, application, version, threads, threadId, threadName);
                return;
            case CrashAction.Send:
                try
                {
                    if (CrashReportSender.IsDisabled)
                        throw new InvalidOperationException("Crash sending is disabled in this build.");
                    CrashReportSender.SendAsync(report, application, exception, CrashReportSender.ResolveDsn(),
                        threads: threads, crashedThreadId: threadId, crashedThreadName: threadName).GetAwaiter().GetResult();
                }
                catch
                {
                    // A failed send must not lose the report
                    SaveToStore(report, exception, application, version, threads, threadId, threadName);
                }
                return;
        }

        // Attended: the reporter is spawned with our pid, and we block until it closes. This freezes the host like a modal
        // dialog would, and lets the reporter write a full memory dump of this live process on demand. No reporter: the run
        // stays for 'stride crash send'.
        var run = SaveToStore(report, exception, application, version, threads, threadId, threadName);
        if (run == null)
            return;
        try
        {
            using var reporter = NativeCrashReporting.TrySpawnHostCrashReporter(run.Directory);
            reporter?.WaitForExit();
        }
        catch
        {
            // No reporter window: the run stays in the store
        }
    }

    /// <summary>
    /// Persists the report to the crash store with the structured exception, the thread snapshot and a dump of
    /// this process: a scrubbed triage dump (stacks and modules, sendable) or, under STRIDE_CRASH_DUMP=full, a
    /// full-memory one (unscrubbed, kept local). The reporter writes the dump, as a process can't safely dump
    /// itself; without a reporter, or off Windows, the report is saved without one. Returns the run, or null when
    /// the store could not be written.
    /// </summary>
    private static CrashRun SaveToStore(CrashReportData report, Exception exception, string application, string version,
        IReadOnlyList<StoredThread> threads, int threadId, string threadName)
    {
        try
        {
            var crash = StoredCrash.FromReportData(report);
            crash.Application = application;
            crash.Version = version;
            crash.Environment = CrashReportSender.BuildEnvironment ?? "local";
            crash.Dsn = CrashReportSender.ResolveDsn();
            crash.TimestampUtc = DateTime.UtcNow.ToString("o");
            crash.Signature = CrashSignature.Compute(exception, application);
            crash.Exceptions = StoredException.Capture(exception);
            crash.Threads = threads?.ToList() ?? [];
            crash.CrashedThreadId = threadId;
            crash.CrashedThreadName = threadName;

            var run = new CrashStore(application).CreateRun();
            var fullMemory = CrashPolicy.FullMemoryDump();
            crash.DumpIsFullMemory = fullMemory;
            run.Add(crash, path => NativeCrashReporting.TryDumpThisProcess(path, fullMemory));
            return run;
        }
        catch
        {
            // Saving the report must never mask the crash handling itself
            return null;
        }
    }
}
