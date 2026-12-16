// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Reflection;
using System.Text;

namespace Stride.CrashReport;

/// <summary>
/// Sends crash reports to Sentry. Official builds bake their destination in through the StrideSentryDsn property;
/// source builds without one send to the dev key of their app's project, and a fork's builds without one send
/// nothing. A stored crash records the destination of the app that crashed, so another tool's send reaches the
/// same project.
/// </summary>
public static class CrashReportSender
{
    // The client keys of source builds, one per Sentry project, each rate-limited in Sentry. Their reports have the
    // environment local or unofficial, which keeps them out of the release ones; they are only sent when the user
    // chose to. The launcher, the CLI and the engine have version numbers of their own, hence a project each.
    private const string EngineDevDsn = "https://02fb7413a0b67d83238b9f8ff7860325@crash.stride3d.net/4511870588878928";
    private const string LauncherDevDsn = "https://33a8a184354e241a4e9fdcfafc8c2f45@crash.stride3d.net/4512609910849616";
    private const string CliDevDsn = "https://60a2dac05870b8e90e42f4f10397f355@crash.stride3d.net/4512609959870544";

    /// <summary>DSN baked in at build time, if any.</summary>
    public static string BuildDsn { get; } = GetMetadata("SentryDsn");

    // The engine's DSN in the CLI's release, for the saved crashes of engine apps that recorded none (older builds).
    private static readonly string BuildEngineDsn = GetMetadata("SentryEngineDsn");

    /// <summary>True when the build opted out of crash sending entirely (StrideSentryDsn=false).</summary>
    public static bool IsDisabled { get; } = GetMetadata("SentryDisabled") == "true";

    // The -devN suffix of the checkout this was built in, empty in a CI or package build. The launcher and the CLI
    // have version numbers of their own, without it, so it is the one sign that they were built from source.
    private static readonly string CheckoutSuffix = GetMetadata("CheckoutSuffix") ?? "";

    /// <summary>
    /// The Distribution of a fork (SharedAssemblyInfo.cs), empty in Stride's own builds. Sent as the distribution tag,
    /// as the launcher and the CLI don't have it in their versions.
    /// </summary>
    public static string BuildDistribution { get; } = GetMetadata("Distribution") ?? "";

    /// <summary>
    /// The Sentry environment of this build's crashes: the one baked in by Stride's CI (release, nightly), else local
    /// for a build of a dev checkout, else unofficial.
    /// </summary>
    public static string BuildEnvironment { get; } = GetMetadata("SentryEnvironment") ?? (CheckoutSuffix.Length != 0 ? "local" : "unofficial");

    /// <summary>The crash-reporting privacy policy, linked from the hosts' About pages.</summary>
    public const string PrivacyPolicyUrl = "https://stride3d.net/legal/privacy-policy";

    /// <summary>
    /// The DSN to send a crash of <paramref name="applicationName"/> to, or null when there is none: an explicit
    /// override wins, else the build's engine DSN for an engine app, else the build DSN, else the dev key of the app's
    /// project, except in a fork, whose reports never come to Stride's projects. Always null when sending is disabled.
    /// </summary>
    public static string ResolveDsn(string applicationName, string overrideDsn = null)
        => IsDisabled ? null
            : !string.IsNullOrEmpty(overrideDsn) ? overrideDsn
            : !string.IsNullOrEmpty(BuildEngineDsn) && applicationName is not ("Launcher" or "Cli") ? BuildEngineDsn
            : !string.IsNullOrEmpty(BuildDsn) ? BuildDsn
            : BuildDistribution.Length != 0 ? null
            : applicationName switch { "Launcher" => LauncherDevDsn, "Cli" => CliDevDsn, _ => EngineDevDsn };

    /// <summary>The DSN to send a stored crash to, or null when there is none: the override, else the crash's own, else this build's.</summary>
    public static string ResolveDsn(StoredCrash crash, string overrideDsn = null)
        => ResolveDsn(crash.Application, string.IsNullOrEmpty(overrideDsn) ? crash.Dsn : overrideDsn);

    /// <summary>True when this build's crashes have somewhere to go.</summary>
    public static bool HasDestination => ResolveDsn(applicationName: null) != null;

    /// <summary>
    /// The version of the running application for its crash reports, with this checkout's -devN suffix when a source
    /// build's own version lacks it, so its crashes never count as those of the release with the same number.
    /// </summary>
    public static string ApplicationVersion(string informational = null)
    {
        informational ??= Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
            return "unknown";
        var plus = informational.IndexOf('+');
        var version = plus >= 0 ? informational[..plus] : informational;
        if (CheckoutSuffix.Length == 0 || version.EndsWith(CheckoutSuffix, StringComparison.Ordinal))
            return informational;
        return version + CheckoutSuffix + (plus >= 0 ? informational[plus..] : "");
    }

    public static Task SendAsync(CrashReportData report, string applicationName, Exception exception, string dsn, bool includeMinidump = false,
        string feedbackName = null, string feedbackEmail = null, string feedbackMessage = null,
        IReadOnlyList<StoredThread> threads = null, int? crashedThreadId = null, string crashedThreadName = null)
    {
        // In-process hosts (GameStudio, launcher) crash as themselves: identity comes from the running
        // assembly, and, if asked, the reporter dumps the still-live faulting process on the spot.
        var (version, commit) = SplitVersion(ApplicationVersion());
        var minidump = includeMinidump ? TryDumpThisProcess() : null;
        return SendCoreAsync(report, applicationName, version, commit, BuildEnvironment, BuildDistribution,
            exception, dsn, minidump, attachments: null, feedbackName, feedbackEmail, feedbackMessage,
            fingerprint: null, structuredExceptions: null, // a live exception groups by, and renders, its own stack
            threads, crashedThreadId, crashedThreadName, fatal: true);
    }

    // A scrubbed triage dump of this process, written by the reporter; null without one.
    private static byte[] TryDumpThisProcess()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stride-crash-{Environment.ProcessId}-{Guid.NewGuid():N}.dmp");
        try
        {
            return NativeCrashReporting.TryDumpThisProcess(path, fullMemory: false) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            try { File.Delete(path); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Sends a crash a headless tool captured earlier and wrote to disk. The originating process is gone, so
    /// identity (app / version / environment), destination and dump come from the <paramref name="crash"/> file,
    /// not from this sender's own assembly.
    /// </summary>
    /// <param name="overrideDsn">A DSN that wins over the crash's own; else the crash's, else this build's.</param>
    public static Task SendAsync(StoredCrash crash, byte[] dump, string overrideDsn = null,
        IReadOnlyList<(string Name, byte[] Bytes)> attachments = null,
        string feedbackName = null, string feedbackEmail = null, string feedbackMessage = null)
    {
        var (version, commit) = SplitVersion(crash.Version);
        var environment = string.IsNullOrEmpty(crash.Environment) ? "local" : crash.Environment;
        var dsn = ResolveDsn(crash, overrideDsn);
        // No live Exception object survives the handoff; the event is rebuilt from the stored report text.
        return SendCoreAsync(crash.ToReportData(), crash.Application, version, commit, environment, crash.Distribution,
            exception: null, dsn, dump, attachments, feedbackName, feedbackEmail, feedbackMessage,
            fingerprint: crash.Signature, structuredExceptions: crash.Exceptions,
            crash.Threads, crash.CrashedThreadId, crash.CrashedThreadName, fatal: !crash.NonFatal);
    }

    // Drop the +g<sha> metadata so the release matches the NuGet version and git tag; the commit travels as a tag.
    internal static (string version, string commit) SplitVersion(string informational)
    {
        informational ??= "unknown";
        var plus = informational.IndexOf('+');
        var version = plus >= 0 ? informational[..plus] : informational;
        var commit = plus >= 0 ? informational[(plus + 1)..].TrimStart('g') : null;
        return (version, commit);
    }

    private static async Task SendCoreAsync(CrashReportData report, string applicationName, string version, string commit, string environment, string distribution,
        Exception exception, string dsn, byte[] minidump, IReadOnlyList<(string Name, byte[] Bytes)> attachments,
        string feedbackName, string feedbackEmail, string feedbackMessage, string fingerprint,
        IReadOnlyList<StoredException> structuredExceptions,
        IReadOnlyList<StoredThread> threads, int? crashedThreadId, string crashedThreadName, bool fatal)
    {
        if (string.IsNullOrEmpty(dsn))
            throw new InvalidOperationException("This build has no crash report destination.");

        // Application name doubles as the "application" tag and, lowercased, the release package id (e.g.
        // "GameStudio" -> gamestudio@version). No "Stride" prefix: every report already lands in a Stride project.
        var package = applicationName.Replace(" ", "").ToLowerInvariant();

        // The SDK never surfaces an upload failure: CaptureEvent queues, FlushAsync waits or times out, and a
        // transport error is only logged. The callers delete the report once "sent", so a silent failure (offline,
        // a proxy, a rejected envelope) would lose it. Watch the HTTP outcomes and throw below when nothing landed.
        var upload = new UploadOutcome();
        using var sdk = SentrySdk.Init(options =>
        {
            options.Dsn = dsn;
            options.CreateHttpMessageHandler = () => upload;
            options.Release = $"{package}@{version}";
            options.Environment = environment;
            options.IsGlobalModeEnabled = true;
            options.AutoSessionTracking = false;
            // Not raised at the fault site, so the current stack/assemblies are the reporter's, not the crash. Keep
            // them only for an in-process crash; group via the fingerprint below.
            options.AttachStacktrace = false;
            options.ReportAssembliesMode = exception != null ? ReportAssembliesMode.Version : ReportAssembliesMode.None;
            // No user identity beyond the SDK's random installation id; a contact email only travels
            // through the feedback when the user typed one
            options.SendDefaultPii = false;
            // BeforeSend runs after the SDK's processors filled in the exception chain of a live exception.
            options.SetBeforeSend((sentryEvent, _) => Anonymize(Retitle(sentryEvent, applicationName, report["AssetType"])));
        });

        SentrySdk.ConfigureScope(scope =>
        {
            scope.AddAttachment(Encoding.UTF8.GetBytes(report.ToString()), "report.txt");
            // Deliberately not AttachmentType.Minidump: that would make Sentry synthesize a second event
            // from the dump; this is a plain file for maintainers to download into a debugger
            if (minidump != null)
                scope.AddAttachment(minidump, "minidump.dmp");
            // Opt-in files the user checked in the reporter (e.g. the failing asset's definition), already scrubbed.
            if (attachments != null)
                foreach (var (name, bytes) in attachments)
                    scope.AddAttachment(bytes, name);
            scope.SetTag("application", applicationName);
            if (!string.IsNullOrEmpty(distribution))
                scope.SetTag("distribution", distribution);
            if (commit != null)
                scope.SetTag("commit", commit);
            MapReport(scope, report);
        });

        SentryEvent sentryEvent;
        if (exception != null)
            sentryEvent = new SentryEvent(exception);                       // live crash: the SDK builds the frames
        else if (structuredExceptions is { Count: > 0 })
            sentryEvent = BuildEventFromStored(structuredExceptions);       // handoff managed crash: rebuild the frames
        else
            // A native crash whose dump could not be walked: no frames, but still an exception (not a bare message)
            // so its title has the same shape as every other crash.
            sentryEvent = new SentryEvent { SentryExceptions = [new Sentry.Protocol.SentryException { Type = "NativeCrash", Value = report["Exception"] ?? "Unknown crash" }] };
        sentryEvent.Level = fatal ? SentryLevel.Fatal : SentryLevel.Error;
        // Group by the crash's signature, not the reporter's stack or message.
        if (!string.IsNullOrEmpty(fingerprint))
            sentryEvent.SetFingerprint([fingerprint]);

        // Link the crashing thread to the exception so Sentry shows its stack there and the snapshot stacks for the rest.
        if (crashedThreadId is int crashedId && sentryEvent.SentryExceptions != null)
            foreach (var sentryException in sentryEvent.SentryExceptions)
                sentryException.ThreadId = crashedId;
        var threadList = BuildThreads(threads, crashedThreadId, crashedThreadName);
        if (threadList.Count > 0)
            sentryEvent.SentryThreads = threadList;

        var eventId = SentrySdk.CaptureEvent(sentryEvent);

        // The user's own words are sent as-is: typing them is the consent
        if (!string.IsNullOrWhiteSpace(feedbackName) || !string.IsNullOrWhiteSpace(feedbackEmail) || !string.IsNullOrWhiteSpace(feedbackMessage))
        {
            var feedback = new SentryFeedback(
                string.IsNullOrWhiteSpace(feedbackMessage) ? "No description provided." : feedbackMessage.Trim(),
                contactEmail: string.IsNullOrWhiteSpace(feedbackEmail) ? null : feedbackEmail.Trim(),
                name: string.IsNullOrWhiteSpace(feedbackName) ? null : feedbackName.Trim(),
                associatedEventId: eventId);
            SentrySdk.CaptureFeedback(feedback);
        }

        await SentrySdk.FlushAsync(TimeSpan.FromSeconds(15));
        upload.ThrowIfNothingLanded();
    }

    // The outcome of the SDK's HTTP requests during one send: a failure (an exception, or a non-success status) or
    // no completed request at all (the flush timed out with the envelope still queued) means the report did not
    // reach Sentry, and the caller must keep it.
    private sealed class UploadOutcome : DelegatingHandler
    {
        private int succeeded;
        private string failure;

        public UploadOutcome() : base(new HttpClientHandler()) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode)
                    Interlocked.Increment(ref succeeded);
                else
                    failure ??= $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                return response;
            }
            catch (Exception exception)
            {
                failure ??= exception.Message;
                throw;
            }
        }

        public void ThrowIfNothingLanded()
        {
            if (failure != null)
                throw new IOException("Crash report upload failed: " + failure);
            if (succeeded == 0)
                throw new IOException("Crash report upload timed out.");
        }
    }

    /// <summary>
    /// Maps report entries onto Sentry structures: searchable tags, GPU/memory contexts, log lines and
    /// undo/redo actions as breadcrumbs, everything else as extra data. The full report text stays
    /// attached as report.txt, which is exactly what the window's View report shows.
    /// </summary>
    private static void MapReport(Scope scope, CrashReportData report)
    {
        var gpus = new Dictionary<string, Dictionary<string, string>>();
        var memory = new Dictionary<string, string>();
        string activeAdapter = null;

        foreach (var (key, value) in report.Data)
        {
            switch (key)
            {
                case "Exception":
                    continue; // the event itself
                case "Log":
                    foreach (var line in value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        scope.AddBreadcrumb(line, "log");
                    continue;
                case "LastActions":
                    AddActionBreadcrumbs(scope, value);
                    continue;
                case "StrideVersion":
                    scope.SetTag("stride.version", value);
                    continue;
                case "GraphicsPlatform":
                    scope.SetTag("graphics.api", value);
                    continue;
                case "ThrownIn":
                    scope.SetTag("thrown_in", value);
                    continue;
                case "GraphicsAdapter":
                    activeAdapter = value;
                    continue;
                case "OpenedAssets":
                    scope.Contexts["Opened Assets"] = value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    continue;
            }

            var dot = key.IndexOf('.');
            if (dot > 0 && key.StartsWith("GPU", StringComparison.Ordinal))
            {
                var gpuName = key[..dot];
                if (!gpus.TryGetValue(gpuName, out var gpu))
                    gpus.Add(gpuName, gpu = []);
                gpu[key[(dot + 1)..]] = value;
                continue;
            }
            if (dot > 0 && key.StartsWith("Memory.", StringComparison.Ordinal))
            {
                memory[key[(dot + 1)..]] = value;
                continue;
            }

            scope.SetExtra(key, value);
        }

        foreach (var (name, properties) in gpus)
            scope.Contexts[name.ToLowerInvariant()] = properties;
        if (memory.Count > 0)
            scope.Contexts["memory"] = memory;

        // The adapter the application actually renders with, matched against the WMI inventory for driver info
        if (activeAdapter != null)
        {
            scope.SetTag("gpu.name", activeAdapter);
            scope.Contexts.Gpu.Name = activeAdapter;
            var wmiMatch = gpus.Values.FirstOrDefault(x => x.GetValueOrDefault("Name") == activeAdapter);
            if (wmiMatch != null)
            {
                scope.Contexts.Gpu.VendorName = wmiMatch.GetValueOrDefault("AdapterCompatibility");
                if (wmiMatch.TryGetValue("DriverVersion", out var driverVersion))
                {
                    scope.Contexts.Gpu.Version = driverVersion;
                    scope.SetTag("gpu.driver", driverVersion);
                }
            }
        }
    }

    /// <summary>
    /// Each top-level "* [Name]" line of the actions dump becomes one breadcrumb; its indented operation
    /// lines travel in the breadcrumb data.
    /// </summary>
    private static void AddActionBreadcrumbs(Scope scope, string lastActions)
    {
        string title = null;
        var operations = new List<string>();

        void Flush()
        {
            if (title == null)
                return;
            var data = operations.Count > 0
                ? new Dictionary<string, string> { ["operations"] = string.Join("\n", operations) }
                : null;
            scope.AddBreadcrumb(title, "action", data: data);
            operations.Clear();
        }

        foreach (var line in lastActions.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("* ", StringComparison.Ordinal))
            {
                Flush();
                title = line[2..].TrimEnd();
            }
            else if (title != null)
            {
                operations.Add(line.Trim());
            }
        }
        Flush();
    }

    // A real Sentry exception event from the stored frames, so a handoff managed crash renders as a proper stacktrace.
    private static SentryEvent BuildEventFromStored(IReadOnlyList<StoredException> stored)
    {
        var exceptions = new List<Sentry.Protocol.SentryException>();
        // Sentry lists the chain innermost-first; ours is outermost-first, so reverse.
        foreach (var ex in stored.AsEnumerable().Reverse())
            exceptions.Add(new Sentry.Protocol.SentryException { Type = ex.Type, Value = ex.Message, Stacktrace = ToStacktrace(ex.Frames) });
        return new SentryEvent { SentryExceptions = exceptions };
    }

    // A Sentry stacktrace from stored frames. .NET frames are newest-first; Sentry wants oldest-first, so reverse.
    private static SentryStackTrace ToStacktrace(IReadOnlyList<StoredFrame> frames)
    {
        var stacktrace = new SentryStackTrace();
        foreach (var frame in ((IEnumerable<StoredFrame>)frames).Reverse())
            stacktrace.Frames.Add(new SentryStackFrame
            {
                Function = frame.Function,
                Module = frame.Module,
                FileName = frame.File,
                LineNumber = frame.Line > 0 ? frame.Line : (int?)null,
                InApp = frame.Module?.StartsWith("Stride", StringComparison.Ordinal) == true,
            });
        return stacktrace;
    }

    // A Sentry thread list from the snapshot, plus the crashing thread flagged (its stack comes from the exception).
    private static IReadOnlyList<SentryThread> BuildThreads(IReadOnlyList<StoredThread> threads, int? crashedThreadId, string crashedThreadName)
    {
        var list = new List<SentryThread>();
        if (crashedThreadId is int id)
            list.Add(new SentryThread { Id = id, Name = crashedThreadName, Crashed = true, Current = true });
        foreach (var t in threads ?? (IReadOnlyList<StoredThread>)Array.Empty<StoredThread>())
            list.Add(new SentryThread { Id = t.Id, Name = t.Name, Crashed = false, Stacktrace = ToStacktrace(t.Frames) });
        return list;
    }

    /// <summary>
    /// The Sentry event carries its own copy of messages and stack frames, so it needs the same scrubbing
    /// as the report text.
    /// </summary>
    // Sentry titles an issue by its outermost exception's type. Ours reads "[App] Kind (AssetType)": the app, because
    // the list shows no tags and one bug seen from two apps is two issues anyway (the signature has the step kind);
    // the asset type for compiler crashes, because it is what the crash is about; never the version, which is a tag
    // and would split a title per release. Inner exceptions keep their real type, so the chain reads as usual.
    internal static SentryEvent Retitle(SentryEvent sentryEvent, string applicationName, string assetType)
    {
        var chain = sentryEvent.SentryExceptions?.ToList();
        if (chain is not { Count: > 0 })
            return sentryEvent;
        chain[^1].Type = Title(applicationName, TitleKind(chain.Select(e => e.Type).ToList()), assetType);
        sentryEvent.SentryExceptions = chain;
        return sentryEvent;
    }

    /// <summary>The issue title for a crash: "[App] Kind (AssetType)", the asset type only when known.</summary>
    public static string Title(string applicationName, string kind, string assetType)
        => $"[{applicationName}] {kind}" + (string.IsNullOrEmpty(assetType) ? "" : $" ({assetType})");

    // The kind named in the title: the outermost type, short, unless it is a pure wrapper (reflection, a type
    // initializer, a task) around the inner one, which is then the crash worth naming.
    public static string TitleKind(IReadOnlyList<string> chainInnermostFirst)
    {
        var outer = ShortTypeName(chainInnermostFirst[^1]);
        if (chainInnermostFirst.Count > 1
            && outer is "TargetInvocationException" or "TypeInitializationException" or "AggregateException")
            return ShortTypeName(chainInnermostFirst[^2]);
        return outer;
    }

    private static string ShortTypeName(string fullName)
    {
        if (string.IsNullOrEmpty(fullName))
            return "Exception";
        var generic = fullName.IndexOf('`');
        if (generic >= 0)
            fullName = fullName[..generic];
        return fullName[(fullName.LastIndexOf('.') + 1)..];
    }

    private static SentryEvent Anonymize(SentryEvent sentryEvent)
    {
        // Keep only the install id, no location. A concrete non-routable IP is used rather than null so
        // Sentry does not fall back to the forwarded client IP for geolocation; 0.0.0.0 geolocates to nothing.
        sentryEvent.User.IpAddress = "0.0.0.0";
        // The SDK's automatic device context carries the timezone: a coarse location, the very thing the zeroed
        // IP avoids, and of no use for a crash.
        if (sentryEvent.Contexts.Device is { } device)
            device.Timezone = null;

        if (sentryEvent.Message != null)
        {
            sentryEvent.Message.Formatted = CrashReportAnonymizer.Scrub(sentryEvent.Message.Formatted);
            sentryEvent.Message.Message = CrashReportAnonymizer.Scrub(sentryEvent.Message.Message);
        }

        foreach (var exception in sentryEvent.SentryExceptions ?? [])
        {
            exception.Value = CrashReportAnonymizer.Scrub(exception.Value);
            foreach (var frame in exception.Stacktrace?.Frames ?? [])
            {
                frame.FileName = CrashReportAnonymizer.Scrub(frame.FileName);
                frame.AbsolutePath = CrashReportAnonymizer.Scrub(frame.AbsolutePath);
            }
        }

        return sentryEvent;
    }

    private static string GetMetadata(string key)
    {
        return typeof(CrashReportSender).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(x => x.Key == key)?.Value;
    }
}
