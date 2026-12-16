// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Stride.CrashReport;

/// <summary>
/// Reports an error that an application caught and recovered from, as <see cref="CrashPolicy"/> decides for a crash: the
/// reporter opens on it when someone is at the desktop, else the report is saved, sent or ignored.
/// </summary>
/// <remarks>
/// Call <see cref="Report"/> in the catch block, or <see cref="Capture"/> there when the user asks for the report later. Both
/// do nothing until the application called <see cref="Initialize"/>, so tests and tools that run the same code never open a
/// reporter.
/// </remarks>
public static class NonFatalErrorReporting
{
    private static readonly object gate = new();
    private static readonly HashSet<string> reported = [];
    private static string? application;
    private static string? version;
    private static Func<Assembly, bool>? isProjectCode;

    /// <summary>Turns reporting on for an application.</summary>
    /// <param name="applicationName">The application, for example "GameStudio".</param>
    /// <param name="applicationVersion">The version of the application.</param>
    /// <param name="isProjectAssembly">Whether an assembly is one of the user's project: a report says when its code threw the error.</param>
    public static void Initialize(string applicationName, string applicationVersion, Func<Assembly, bool>? isProjectAssembly = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(applicationName);
        version = string.IsNullOrEmpty(applicationVersion) ? "unknown" : applicationVersion;
        isProjectCode = isProjectAssembly;
        application = applicationName;
    }

    /// <summary>Reports an exception the application caught while it did <paramref name="activity"/>, and recovered from.</summary>
    /// <param name="exception">The exception caught.</param>
    /// <param name="activity">What the application was doing, as it ends "Game Studio hit an error while …", for example "reloading the game assemblies".</param>
    /// <param name="details">More entries of the report. An <c>Asset</c> entry also names the asset in the reporter.</param>
    /// <remarks>
    /// Never throws. An error is reported once in the life of the process, whatever the user did with the report, also when the
    /// code of the user's project threw it: Game Studio may have called that code with a wrong state. On Windows, it takes the
    /// stacks of the other threads before it returns (about 0.1 s).
    /// </remarks>
    public static void Report(Exception exception, string activity, CrashReportData? details = null)
    {
        try
        {
            if (!IsEnabled() || exception is null)
                return;

            var signature = CrashSignature.Compute(exception, activity);
            lock (gate)
            {
                if (!reported.Add(signature))
                    return;
            }
            Deliver(new CapturedError(exception, activity, details, signature), requestedByUser: false);
        }
        catch
        {
            // Reporting an error must never add one
        }
    }

    /// <summary>
    /// Captures an exception the application caught while it did <paramref name="activity"/>, for a report the user may ask for
    /// later (<see cref="CapturedError.Send"/>).
    /// </summary>
    /// <param name="exception">The exception caught.</param>
    /// <param name="activity">What the application was doing, as it ends "Game Studio hit an error while …".</param>
    /// <param name="details">More entries of the report. An <c>Asset</c> entry also names the asset in the reporter.</param>
    /// <returns>The error, or <c>null</c> when errors are not reported.</returns>
    /// <remarks>Call it in the catch block: on Windows, it takes the stacks of the other threads (about 0.1 s). Never throws.</remarks>
    public static CapturedError? Capture(Exception exception, string activity, CrashReportData? details = null)
    {
        try
        {
            if (!IsEnabled() || exception is null)
                return null;
            return new CapturedError(exception, activity, details, CrashSignature.Compute(exception, activity));
        }
        catch
        {
            return null;
        }
    }

    private static bool IsEnabled() => application is not null && CrashPolicy.ResolveAction() != CrashAction.Ignore;

    internal static void MarkReported(string signature)
    {
        lock (gate)
            reported.Add(signature);
    }

    // Reading the PDBs for the stack, the files and the start of the reporter take time: not on the thread of the caller, often
    // the UI thread
    internal static void Deliver(CapturedError error, bool requestedByUser)
        => Task.Run(() =>
        {
            try
            {
                var action = CrashPolicy.ResolveAction();
                if (action == CrashAction.Ignore)
                    return;

                var crash = error.CreateCrash(application!, version!);
                // The reports of an attended session go to the directory of this session, as the crashes of its builds
                var store = new CrashStore(application!, action == CrashAction.Report ? CompilerCrashRouting.CrashDirectory : null);
                if (!requestedByUser && store.IsSuppressed(crash.Signature, crash.Version))
                    return;

                if (action == CrashAction.Send)
                {
                    try
                    {
                        if (CrashReportSender.IsDisabled)
                            throw new InvalidOperationException("Crash sending is disabled in this build.");
                        CrashReportSender.SendAsync(crash, dump: null).GetAwaiter().GetResult();
                        return;
                    }
                    catch
                    {
                        // A failed send must not lose the report
                    }
                }

                CrashRun run;
                lock (gate)
                {
                    run = store.CreateRun();
                    run.Add(crash);
                }
                if (action == CrashAction.Report)
                    NativeCrashReporting.TrySpawnReporter(run.Directory, CompilerCrashRouting.OwnerWindow, requestedByUser);
            }
            catch
            {
                // Reporting an error must never add one
            }
        });

    /// <summary>
    /// The method of the user's project that threw <paramref name="exception"/>, or <c>null</c> when it was another code.
    /// </summary>
    /// <remarks>
    /// In each exception of the chain (a wrapper such as TargetInvocationException carries the exception of the project's code),
    /// the frame that threw, past the frames of .NET, which throw for their caller (an index out of range, a bad argument).
    /// Stride's own assemblies are not the project's code, also when a package of the project brings them (an editor plugin).
    /// </remarks>
    internal static string? ProjectThrowingMethod(Exception exception)
    {
        if (isProjectCode is null)
            return null;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (ThrowingMethod(current) is { DeclaringType: { } type } method
                && type.Assembly.GetName().Name?.StartsWith("Stride.", StringComparison.Ordinal) != true
                && isProjectCode(type.Assembly))
                return FrameNames.Qualified(type.FullName, method.Name);
        }
        return null;
    }

    private static MethodBase? ThrowingMethod(Exception exception)
    {
        foreach (var frame in new StackTrace(exception, fNeedFileInfo: false).GetFrames())
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType?.Assembly is { } assembly && !IsDotNet(assembly))
                return method;
        }
        return null;
    }

    private static bool IsDotNet(Assembly assembly)
    {
        var name = assembly.GetName().Name ?? "";
        return name is "System" or "mscorlib" or "netstandard"
            || name.StartsWith("System.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.", StringComparison.Ordinal);
    }
}

/// <summary>An error the application caught, with what the other threads were doing then (<see cref="NonFatalErrorReporting.Capture"/>).</summary>
public sealed class CapturedError
{
    private readonly Exception exception;
    private readonly string activity;
    private readonly CrashReportData? details;
    private readonly string signature;
    private readonly List<StoredThread> threads;
    private readonly int threadId;
    private readonly string? threadName;
    private readonly string? projectMethod;

    // Taken here, in the catch block, so that the other threads show what they did when the error happened, not when the report
    // is made. The stack of the exception is the one recorded when it was thrown. No dump: the catch block already unwound the
    // frames that threw, so a dump would show where the report was made.
    internal CapturedError(Exception exception, string activity, CrashReportData? details, string signature)
    {
        this.exception = exception;
        this.activity = activity;
        this.details = details;
        this.signature = signature;
        projectMethod = NonFatalErrorReporting.ProjectThrowingMethod(exception);
        threads = ThreadSnapshot.CaptureAtCurrentThread(out threadId, out threadName);
    }

    /// <summary>
    /// Opens the reporter on the error, or saves or sends it, as for a crash: also for an error already reported, and for one the
    /// user chose not to see again. Returns at once and never throws.
    /// </summary>
    public void Send()
    {
        try
        {
            NonFatalErrorReporting.MarkReported(signature);
            NonFatalErrorReporting.Deliver(this, requestedByUser: true);
        }
        catch
        {
            // Reporting an error must never add one
        }
    }

    internal StoredCrash CreateCrash(string application, string version)
    {
        var report = new CrashReportData
        {
            ["Application"] = application,
            ["StrideVersion"] = version,
            ["Activity"] = activity,
            // Who threw is not whose bug it is (Game Studio may call the project's code with a wrong state): a tag for the triage
            ["ThrownIn"] = projectMethod is null ? "stride" : "project",
            ["ProjectMethod"] = projectMethod,
            ["ThreadName"] = threadName ?? "",
            ["RuntimeVersion"] = Environment.Version.ToString(),
            ["OsVersion"] = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}",
            ["ProcessorCount"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
            ["Exception"] = exception.ToString(),
        };
        if (details is not null)
        {
            foreach (var (key, value) in details.Data)
                report[key] = value;
        }
        CrashReportAnonymizer.Scrub(report);

        var crash = StoredCrash.FromReportData(report);
        crash.Application = application;
        crash.Version = version;
        crash.Environment = CrashReportSender.BuildEnvironment ?? "local";
        crash.Dsn = CrashReportSender.ResolveDsn();
        crash.TimestampUtc = DateTime.UtcNow.ToString("o");
        crash.Signature = signature;
        crash.NonFatal = true;
        crash.Exceptions = StoredException.Capture(exception);
        crash.Threads = threads;
        crash.CrashedThreadId = threadId;
        crash.CrashedThreadName = threadName;
        if (!string.IsNullOrEmpty(report["Asset"]))
            crash.AffectedAssets.Add(report["Asset"]);
        return crash;
    }
}
