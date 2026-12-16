// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace Stride.CrashReport
{
    /// <summary>
    /// Arms in-process capture of native access violations for an application. A native crash (native interop,
    /// GPU drivers, audio) kills the process before the managed unhandled-exception handlers can run, so this
    /// writes a triage minidump plus a <see cref="StoredCrash"/> to the crash store at fault time and, when
    /// attended, spawns the out-of-process reporter for consent. Windows/CoreCLR only; a no-op elsewhere.
    /// </summary>
    /// <remarks>
    /// Shared entry point for the GUI/CLI hosts; the asset compiler wires the handler itself but reuses
    /// <see cref="ResolveCrashReporter"/> and <see cref="TrySpawnReporter"/>.
    /// </remarks>
    public static class NativeCrashReporting
    {
        private static bool installed;

        /// <summary>
        /// Arms native-crash capture for <paramref name="applicationName"/> (e.g. "GameStudio"). The host must ship
        /// libstridecrash and a reporter (the Launcher and the CLI don't, so they don't call it).
        /// Safe to call once at startup; later calls are ignored. Off-Windows, under NativeAOT, or when
        /// STRIDE_CRASH_MODE=off, it does nothing.
        /// </summary>
        public static void Install(string applicationName, string version = null, string environment = null)
        {
            if (installed || !OperatingSystem.IsWindows())
                return;
            if (CrashPolicy.ResolveMode() == CrashMode.Off)
                return;

            installed = true;

            var informational = version ?? Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var resolvedVersion = string.IsNullOrEmpty(informational) ? "unknown" : informational;
            var resolvedEnvironment = environment ?? CrashReportSender.BuildEnvironment ?? "local";

            string dumpDir;
            try
            {
                // The reporter creates this run only if a crash fires, so a normal launch leaves nothing on disk.
                dumpDir = new CrashStore(applicationName).ReserveRunPath();
            }
            catch
            {
                return; // Can't resolve the store (e.g. permissions); nothing to arm.
            }

            // Out-of-process capture: resolve the reporter and arm the native trigger, passing the host's identity on
            // its command line. A managed VEH is unsupported (dotnet/runtime#119142) and can turn a caught exception
            // fatal; revisit this out-of-process design if a supported managed VEH lands.
            var reporter = ResolveCrashReporter();
            if (reporter == null || !reporter.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return;

            try { NativeInvoke.stride_crash_install(reporter, dumpDir, CaptureTimeoutMilliseconds, applicationName, resolvedVersion, resolvedEnvironment); }
            catch { return; }
        }

        // The crashing thread stays frozen while the reporter captures the dump; this bounds that wait so a
        // missing or wedged reporter can't hang the (already dying) process indefinitely.
        private const uint CaptureTimeoutMilliseconds = 30000;

        /// <summary>
        /// The dedup signature for a native crash: the faulting frame (<c>module+0x&lt;rva&gt;</c>) when the handler
        /// resolved one, else a per-dump fallback that does not group. Prefixed so native crashes stay distinct from
        /// managed signatures. Shared with the asset compiler's own native handler.
        /// </summary>
        public static string NativeSignature(string faultingFrame, string dumpPath)
            => "NativeCrash|" + (string.IsNullOrEmpty(faultingFrame) ? Path.GetFileNameWithoutExtension(dumpPath) : faultingFrame);

        /// <summary>
        /// Recovers the faulting frame (<c>module+0x&lt;rva&gt;</c>) from a minidump, post-mortem. On Windows the
        /// vectored handler computes this live at fault time; on Linux/macOS the runtime's <c>createdump</c> writes
        /// only the dump, so the frame is parsed back out of it here (same value, so the signature matches). Returns
        /// null when the dump carries no exception record or the address is outside every module.
        /// </summary>
        public static string FaultingFrameFromDump(string dumpPath) => MinidumpReader.FaultingFrame(dumpPath);

        /// <summary>
        /// The crash-report exception line for a native access violation: the faulting frame when known, the asset
        /// being compiled and the managed fault site when the dump walk found them. This is what the report text and
        /// the reporter window show; Sentry's title comes from <see cref="NativeCrashValue"/> instead.
        /// </summary>
        public static string NativeCrashMessage(string faultingFrame, string assetLabel = null, string managedFaultSite = null)
        {
            var message = $"Native crash (access violation) in {NativeLocation(faultingFrame)}";
            if (!string.IsNullOrEmpty(assetLabel))
                message += $" while compiling {assetLabel}";
            if (!string.IsNullOrEmpty(managedFaultSite))
                message += $"; managed fault site {managedFaultSite}";
            return message + ". See the attached minidump for the faulting thread and loaded modules.";
        }

        /// <summary>
        /// The one-line value of a native crash's synthetic exception, Sentry's subtitle under the issue title: the
        /// native location only. The managed stack travels as frames, and its top frame is the culprit line Sentry
        /// shows already, so repeating it here would hide the one detail the stack can't give.
        /// </summary>
        public static string NativeCrashValue(string faultingFrame) => $"Access violation in {NativeLocation(faultingFrame)}";

        private static string NativeLocation(string faultingFrame) => string.IsNullOrEmpty(faultingFrame) ? "native code" : faultingFrame;

        /// <summary>
        /// Launches the out-of-process reporter for a crash run, returning false when the reporter can't be
        /// found (the caller then leaves the crash on disk for <c>stride crash send</c>). Fire-and-forget: the
        /// reporter is a separate GUI process that outlives the crashing one. <paramref name="ownerWindow"/>, a
        /// Win32 HWND of the live host's main window, makes the reporter an owned window of it: above the host but
        /// not above other apps, minimized with it, never modal. Ignored when zero or off Windows. <paramref name="requested"/>:
        /// the user asked for this report, so the reporter shows it also when the user chose not to see that crash again.
        /// </summary>
        public static bool TrySpawnReporter(string runDirectory, IntPtr ownerWindow = default, bool requested = false)
            => StartReporter(runDirectory, hostCrash: false, ownerWindow, requested) != null;

        /// <summary>
        /// Launches the reporter for a managed crash of the calling process itself. The caller must stay alive,
        /// blocked on the returned process, until the reporter closes (the runtime waits for an unhandled-exception
        /// handler, so this is the same freeze an in-process modal dialog gave): the reporter gets our pid and can
        /// write a full-memory dump of this still-live process on demand. Null when the reporter can't be found; the
        /// crash then stays on disk for <c>stride crash send</c>.
        /// </summary>
        public static Process TrySpawnHostCrashReporter(string runDirectory) => StartReporter(runDirectory, hostCrash: true, ownerWindow: IntPtr.Zero, requested: false);

        /// <summary>
        /// Has the reporter write a dump of this process to <paramref name="path"/>, a scrubbed triage one or an
        /// unscrubbed full-memory one, and waits for it. False off Windows, without a reporter, or when the dump fails.
        /// </summary>
        /// <remarks>A reporter that times out is left running: killing it in the middle of a dump would leave this
        /// process's threads suspended.</remarks>
        public static bool TryDumpThisProcess(string path, bool fullMemory)
        {
            if (!OperatingSystem.IsWindows())
                return false;
            try
            {
                var reporter = ResolveCrashReporter();
                if (reporter == null || !reporter.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return false;
                var startInfo = CreateReporterStartInfo(reporter);
                startInfo.ArgumentList.Add("--dump-process");
                startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                startInfo.ArgumentList.Add(path);
                if (fullMemory)
                    startInfo.ArgumentList.Add("--full");
                using var process = Process.Start(startInfo);
                if (process == null || !process.WaitForExit(fullMemory ? FullDumpTimeout : TriageDumpTimeout))
                    return false;
                return process.ExitCode == 0 && File.Exists(path);
            }
            catch
            {
                return false;
            }
        }

        // A triage dump takes about a second; a full-memory one of a large host can take minutes.
        private static readonly TimeSpan TriageDumpTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan FullDumpTimeout = TimeSpan.FromMinutes(10);

        private static Process StartReporter(string runDirectory, bool hostCrash, IntPtr ownerWindow, bool requested)
        {
            var reporter = ResolveCrashReporter();
            if (reporter == null)
                return null;

            var startInfo = CreateReporterStartInfo(reporter);
            AddReporterArguments(startInfo, runDirectory, hostCrash, ownerWindow, requested);
            return Process.Start(startInfo);
        }

        private static ProcessStartInfo CreateReporterStartInfo(string reporter)
        {
            ProcessStartInfo startInfo;
            if (reporter.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                // No apphost for this OS (the publish output ships one only for the OS it was built on): run the
                // dll through the shared dotnet host. This is the Unix path, where spawning doesn't leak handles.
                startInfo = new ProcessStartInfo("dotnet") { UseShellExecute = false };
                startInfo.ArgumentList.Add(reporter);
            }
            else
            {
                // Detach fully on Windows: with UseShellExecute=false the reporter inherits our std handles and, under
                // MSBuild's <Exec>, the inherited pipe blocks the build until the reporter closes; ShellExecuteEx inherits
                // nothing. Unix has no such leak (pipes are O_CLOEXEC) and shell-execute there would route through xdg-open.
                startInfo = new ProcessStartInfo(reporter) { UseShellExecute = OperatingSystem.IsWindows() };
            }
            return startInfo;
        }

        private static void AddReporterArguments(ProcessStartInfo startInfo, string runDirectory, bool hostCrash, IntPtr ownerWindow, bool requested)
        {
            startInfo.ArgumentList.Add(runDirectory);
            if (ownerWindow != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                startInfo.ArgumentList.Add("--owner-hwnd");
                startInfo.ArgumentList.Add(ownerWindow.ToInt64().ToString(CultureInfo.InvariantCulture));
            }
            if (hostCrash)
            {
                // The host itself crashed and waits on us: its pid enables the on-demand full dump, and marks the run
                // as a host crash rather than a live session's build (so no session-scoped suppression applies).
                startInfo.ArgumentList.Add("--host-pid");
                startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            }
            if (requested)
                startInfo.ArgumentList.Add("--requested");
            if (!string.IsNullOrEmpty(CrashReportSender.BuildDsn))
            {
                startInfo.ArgumentList.Add("--dsn");
                startInfo.ArgumentList.Add(CrashReportSender.BuildDsn);
            }
        }

        /// <summary>
        /// Locates the reporter to launch. An explicit override wins (dev/testing, odd deploy layouts), then a
        /// sibling copy (the reporter's own publish output, or a host that carries it), then — in a source
        /// checkout — the reporter's dev build output, and finally the newest <c>Stride.CrashReporter</c> package
        /// installed in the NuGet global store. Returns the apphost exe on Windows and the managed dll elsewhere;
        /// null when nothing is found.
        /// </summary>
        public static string ResolveCrashReporter()
        {
            // An explicit override is authoritative: when set, use it, or nothing when it doesn't exist -- don't
            // silently fall back to a different reporter than the dev named (and this lets a bad override force the
            // reporter-missing path for testing).
            var overridePath = Environment.GetEnvironmentVariable("STRIDE_CRASH_REPORTER");
            if (!string.IsNullOrEmpty(overridePath))
                return File.Exists(overridePath) ? overridePath : null;

            return FindReporterIn(AppContext.BaseDirectory) ?? FindReporterInDevTree() ?? FindReporterInStore();
        }

        // Source-checkout layout: the reporter isn't in the NuGet store (a source-built host doesn't restore its
        // own package), it's built under the checkout. Detect the root the same way the NuGet resolver does — walk
        // up for Stride.slnx next to sources/ — then resolve the reporter from its build output, preferring the configuration
        // the caller is running under. Its TFM (the xplat-editor net10.0) differs from the host's, so probe each.
        private static string FindReporterInDevTree()
        {
            try
            {
                var root = FindSourceRoot(AppContext.BaseDirectory);
                if (root == null)
                    return null;

                var reporterBin = Path.Combine(root, "sources", "crashreport", "Stride.CrashReporter", "bin");
                if (!Directory.Exists(reporterBin))
                    return null;

                foreach (var configuration in new[] { ConfigurationFromBinPath(AppContext.BaseDirectory), "Debug", "Release" })
                {
                    if (string.IsNullOrEmpty(configuration))
                        continue;
                    var configurationDirectory = Path.Combine(reporterBin, configuration);
                    if (!Directory.Exists(configurationDirectory))
                        continue;
                    foreach (var tfmDirectory in Directory.GetDirectories(configurationDirectory))
                    {
                        var reporter = FindReporterIn(tfmDirectory);
                        if (reporter != null)
                            return reporter;
                    }
                }
            }
            catch
            {
                // Best effort: a dev-tree probe failure just falls through to the store lookup.
            }
            return null;
        }

        // Walks up looking for Stride.slnx next to sources/, the source-checkout marker the NuGet resolver keys on.
        private static string FindSourceRoot(string startDirectory)
        {
            var directory = startDirectory;
            while (!string.IsNullOrEmpty(directory))
            {
                if (File.Exists(Path.Combine(directory, "Stride.slnx")) && Directory.Exists(Path.Combine(directory, "sources")))
                    return directory;
                directory = Path.GetDirectoryName(directory);
            }
            return null;
        }

        // The <Config> segment of a .../bin/<Config>/<tfm>/ path, or null when the path isn't such a layout.
        private static string ConfigurationFromBinPath(string path)
        {
            var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            for (var i = 0; i < parts.Length - 1; i++)
                if (string.Equals(parts[i], "bin", StringComparison.OrdinalIgnoreCase))
                    return parts[i + 1];
            return null;
        }

        // The reporter ships as a self-contained publish tree: prefer the native apphost on Windows (a GUI-subsystem
        // exe, so no console flashes on launch), else the managed dll run through dotnet. Require the managed dll: an
        // apphost can't run without it, and a Private=false project reference leaks a bare apphost stub (exe + config,
        // no dll or natives) into a consumer's bin — accepting that stub would "spawn" a reporter that instantly dies.
        private static string FindReporterIn(string directory)
        {
            var dll = Path.Combine(directory, "Stride.CrashReporter.dll");
            if (!File.Exists(dll))
                return null;

            if (OperatingSystem.IsWindows())
            {
                var exe = Path.Combine(directory, "Stride.CrashReporter.exe");
                if (File.Exists(exe))
                    return exe;
            }
            return dll;
        }

        // In a real install the reporter is the Stride.CrashReporter package in the NuGet global store, its publish
        // tree under tools/. Only the version this library was built for (CrashReporterVersion, baked by the csproj)
        // is launched: Game Studio and the asset compiler depend on exactly that one. Probes the store directly, no
        // NuGet assemblies in this minimal library. Best-effort: any failure just means "no reporter".
        private static string FindReporterInStore()
        {
            try
            {
                var globalPackages = GlobalPackagesFolder();
                return globalPackages != null ? FindReporterInStore(globalPackages, ReporterVersion) : null;
            }
            catch
            {
                // Best effort: an unreadable store just means the reporter isn't auto-launched.
            }
            return null;
        }

        /// <summary>
        /// The NuGet global packages folder: the one the host's own restore used when Stride.NuGetResolver set
        /// STRIDE_NUGET_PACKAGES at startup (NuGet config honoured), else NUGET_PACKAGES, else NuGet's default.
        /// </summary>
        public static string GlobalPackagesFolder()
        {
            var folder = Environment.GetEnvironmentVariable("STRIDE_NUGET_PACKAGES");
            if (string.IsNullOrEmpty(folder))
                folder = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (string.IsNullOrEmpty(folder))
            {
                var home = Environment.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetEnvironmentVariable("HOME");
                if (string.IsNullOrEmpty(home))
                    return null;
                folder = Path.Combine(home, ".nuget", "packages");
            }
            return folder;
        }

        /// <summary>
        /// The reporter of exactly <paramref name="version"/> in the NuGet global store at <paramref name="globalPackages"/>, or null.
        /// </summary>
        public static string FindReporterInStore(string globalPackages, string version)
        {
            if (string.IsNullOrEmpty(version))
                return null;
            // NuGet lower-cases the id and the version in the store paths.
            var tools = Path.Combine(globalPackages, "stride.crashreporter", version.ToLowerInvariant(), "tools");
            return Directory.Exists(tools) ? FindReporterIn(tools) : null;
        }

        /// <summary>
        /// The Stride.CrashReporter package version this library was built for (empty when built outside the
        /// Stride SDK, where nothing bakes it).
        /// </summary>
        public static string ReporterVersion
            => typeof(NativeCrashReporting).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(x => x.Key == "CrashReporterVersion")?.Value;
    }
}
