// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.Presentation.Avalonia.Services;
using Stride.Core.Presentation.Avalonia.Windows;
using Stride.CrashReport;
using Stride.GameStudio.Avalonia.Helpers;
using Stride.GameStudio.Avalonia.Services;
using Stride.Shaders.Compiler;

namespace Stride.GameStudio.Avalonia.Desktop;

internal sealed class Program
{
    private const int MaxLogMessageCount = 50;
    private static readonly ConcurrentQueue<string> logRingbuffer = new();
    private static int terminating;
    private static bool resetGraphicsApiPreference;
    private static Mutex? instanceMutex;

    /// <summary>
    /// Whether the graphics API preference of the settings was unavailable at startup and must be reset to the default.
    /// </summary>
    public static bool ResetGraphicsApiPreference => resetGraphicsApiPreference;

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    // The UI thread is a single-threaded apartment: on Windows, the clipboard and drag and drop are OLE, which needs one.
    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        ShaderCorpusCapture.Enable();

        // Before Avalonia and Skia start, which load the system HarfBuzz on Linux
        HarfBuzzBinding.BindNow();

        // The persisted graphics API preference isn't staged in this build: fall back to the platform default and reset
        // the setting, so the user isn't stuck in a fail-at-launch loop (there is no window yet to ask the user).
        if (GraphicsApiHostResolver.UnavailablePreference is { } unavailableApi)
        {
            var fallback = GraphicsApiHostResolver.UseFallback();
            Console.Error.WriteLine($"Graphics API '{unavailableApi}' (from Game Studio settings) is not available in this build; continuing with '{fallback}' and resetting the setting to Default.");
            resetGraphicsApiPreference = true;
        }

        try
        {
            // MSBuild is located when the first session opens (PackageSessionPublicHelper.FindAndSetMSBuildVersion loads it in its
            // own context: the SDK's NuGet assemblies must not collide with the editor's own)
            Thread.CurrentThread.Name = "Main thread";

            // The managed handlers can't see a native access violation (native interop, GPU drivers): it kills the process
            // first. The native handler captures such a crash for the reporter (Windows only; a no-op elsewhere).
            NativeCrashReporting.Install("GameStudio");
            // The errors Game Studio recovers from are offered to the reporter too; it marks those the code of the project threw
            NonFatalErrorReporting.Initialize("GameStudio", StrideVersion.NuGetVersion, Stride.Core.Reflection.AssemblyContainer.IsLoadedByContainer);

            // Listen to logger for crash report
            GlobalLogger.GlobalMessageLogged += OnGlobalMessageLogged;
            // The warnings and errors from startup, for the Editor tab of the Output
            GlobalLogBuffer.Instance.Start();

            if (GraphicsApiPreferenceInitializer.OverriddenPreference is { } overriddenApi)
                GlobalLogger.GetLogger("GameStudio").Warning($"The graphics API '{overriddenApi}' of the Game Studio settings is not used: the Avalonia Game Studio renders with {GraphicsApiSelector.HostPreference} for now.");

            // Parse launcher arguments before starting the Avalonia app so that
            // App.LauncherNotifier is set before the first window opens.
            ParseLauncherArgs(args);
            // The session to open and the services to turn off (/DisableThumbnails, /DisablePreview, /DebugEditorGraphics)
            App.Options = StartupOptions.Parse(args);
            foreach (var unknown in App.Options.UnknownArguments)
                GlobalLogger.GetLogger("GameStudio").Warning($"Unknown command line option [{unknown}] ignored.");
            // Another session opens in a new process, started as this one was (from the working directory it has now), on the
            // .NET major its game needs
            var initialSessionPath = App.Options.InitialSessionPath?.ToOSPath();
            var appDllPath = typeof(Program).Assembly.Location;
            var bundle = OperatingSystem.IsMacOS() ? GameStudioBundle.Prepare(appDllPath, GlobalLogger.GetLogger("GameStudio")) : GameStudioBundle.Use.None;
            var processLauncher = new DotNetHostLauncher(appDllPath, args, initialSessionPath, throughBundle: bundle != GameStudioBundle.Use.None);
            // On macOS, Game Studio runs in its bundle: started outside of it, as from a terminal, it starts again there before it
            // reads the session, which macOS would let it read in the name of the terminal
            if (bundle == GameStudioBundle.Use.HandOff && OperatingSystem.IsMacOS() && processLauncher.StartInBundle(args))
                return;
            // The session of the command line may need a newer .NET major than this one: re-execute on it before any window
            if (processLauncher.RelaunchIfNeeded(initialSessionPath, args))
                return;
            App.ProcessLauncher = processLauncher;
            // Lets the launcher see us during uninstall when we run as a dotnet process (see HostInstanceMutex)
            instanceMutex = HostInstanceMutex.Hold(AppContext.BaseDirectory);
            // The marker of a start that dies while plugins load, beside the user's settings (both editors share them)
            App.LoadingMarker = PluginLoadingMarker.CreateDefault();
            // The extensions the user installed, listed in the internal settings both editors read, their packages beside them
            App.Extensions = EditorExtensionService.CreateDefault();

            // The name of the menu bar, which App.Name doesn't set inside the Game Studio bundle
            if (OperatingSystem.IsMacOS())
                MacApplicationName.Set(StrideGameStudio.EditorName);
            BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
        }
        catch (Exception ex)
        {
            HandleException(ex, CrashLocation.Main);
        }
    }

    /// <summary>
    /// Parses the <c>/LauncherWindowHandle</c> (Windows) and <c>/LauncherPipe</c> (cross-platform)
    /// arguments injected by the launcher when <c>AutoCloseLauncher</c> is on, and wires up
    /// <see cref="Stride.GameStudio.Avalonia.App.LauncherNotifier"/> to signal the launcher once
    /// the main window is loaded.
    /// </summary>
    private static void ParseLauncherArgs(string[] args)
    {
        IntPtr launcherWindowHandle = IntPtr.Zero;
        string? launcherPipeName = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "/LauncherWindowHandle" && i + 1 < args.Length)
            {
                if (long.TryParse(args[++i], out var hwnd))
                    launcherWindowHandle = new IntPtr(hwnd);
            }
            else if (args[i] == "/LauncherPipe" && i + 1 < args.Length)
            {
                launcherPipeName = args[++i];
            }
        }

        if (launcherWindowHandle != IntPtr.Zero || launcherPipeName is not null)
        {
            var handle = launcherWindowHandle;
            var pipe = launcherPipeName;
            Stride.GameStudio.Avalonia.App.LauncherNotifier = () => NotifyLauncher(handle, pipe);
        }
    }

    /// <summary>
    /// Signals the launcher that Game Studio has started.
    /// On Windows: sends a Win32 <c>WM_CLOSE</c> message to the launcher window handle.
    /// On other platforms (e.g. Linux): connects to the launcher's named pipe and writes a byte.
    /// </summary>
    private static void NotifyLauncher(IntPtr windowHandle, string? pipeName)
    {
        if (OperatingSystem.IsWindows() && windowHandle != IntPtr.Zero)
        {
            SendCloseMessage(windowHandle);
            return;
        }

        if (pipeName is not null)
        {
            _ = SendPipeSignalAsync(pipeName);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SendCloseMessage(IntPtr hWnd)
    {
        const uint WM_CLOSE = 0x0010;
        NativeSendMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessage")]
    [SupportedOSPlatform("windows")]
    private static extern IntPtr NativeSendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static async Task SendPipeSignalAsync(string pipeName)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            await client.ConnectAsync(TimeSpan.FromSeconds(10), default);
            client.WriteByte(1);
        }
        catch (Exception) { }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Linux: Vulkan first, so that the compositor can import the memory of the Vulkan textures the editor's games
            // render into (GpuFramePresenter); then Avalonia's usual GLX, then software rendering
            .With(new X11PlatformOptions
            {
                RenderingMode = [X11RenderingMode.Vulkan, X11RenderingMode.Glx, X11RenderingMode.Software],
                WmClass = "stride-game-studio"
            })
            .WithInterFont()
            .LogToTrace();

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.IsTerminating)
        {
            HandleException(e.ExceptionObject as Exception, CrashLocation.UnhandledException);
        }
    }

    private static void HandleException(Exception? exception, CrashLocation location)
    {
        if (exception == null) return;

        // prevent multiple crash reports
        if (Interlocked.CompareExchange(ref terminating, 1, 0) == 1) return;

        var englishCulture = new CultureInfo("en-US");
        Thread.CurrentThread.CurrentCulture = Thread.CurrentThread.CurrentUICulture = englishCulture;
        // The exception goes to the standard error too: the crash report window may not open (no display, a broken rendering)
        Console.Error.WriteLine($"Game Studio crashed ({location}):");
        Console.Error.WriteLine(exception);
        // Snapshot the other threads on the faulting thread (the crashing thread's stack is in the exception)
        var threads = ThreadSnapshot.CaptureAtCurrentThread(out var crashedThreadId, out var crashedThreadName);
        var threadName = crashedThreadName ?? Thread.CurrentThread.Name;
        var report = new CrashReportData
        {
            ["Application"] = "GameStudio",
            ["StrideVersion"] = StrideVersion.NuGetVersion,
            ["ThreadName"] = threadName ?? "",
            ["RuntimeVersion"] = Environment.Version.ToString(),
            ["CrashLocation"] = location.ToString(),
            ["CurrentDirectory"] = Environment.CurrentDirectory,
            ["CommandArgs"] = string.Join(" ", Environment.GetCommandLineArgs()),
            ["OsVersion"] = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}",
            ["ProcessorCount"] = Environment.ProcessorCount.ToString(),
            ["Exception"] = exception.FormatFull(),
            ["Log"] = string.Concat(logRingbuffer.Select((log, index) => $"{index + 1}: {log}\r\n")),
        };
        // The out-of-process reporter shows the report: Game Studio waits here until the user closes it
        HostCrashReporting.Report(report, exception, "GameStudio", StrideVersion.NuGetVersion, threads, crashedThreadId, threadName);
    }

    private static void OnGlobalMessageLogged(ILogMessage logMessage)
    {
        if (logMessage.Type < LogMessageType.Warning) return;

        logRingbuffer.Enqueue(logMessage.ToString()!);
        while (logRingbuffer.Count > MaxLogMessageCount)
        {
            logRingbuffer.TryDequeue(out _);
        }
    }

    private enum CrashLocation
    {
        Main,
        UnhandledException,
    }
}
