// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Stride.Assets;
using Stride.Assets.Presentation;
using Stride.Assets.Presentation.SceneEditor.Services;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor;
using Stride.Core.Assets.Editor.Components.Build;
using Stride.Core.Assets.Editor.Components.TemplateDescriptions;
using Stride.Core.Assets.Editor.Components.TemplateDescriptions.Views;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.MostRecentlyUsedFiles;
using Stride.Core.Presentation.Interop;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.View;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Presentation.Windows;
using Stride.Core.Translation;
using Stride.Core.Translation.Providers;
using Stride.CrashReport;
using Stride.Editor;
using Stride.Editor.Build;
using Stride.Editor.Preview;
using Stride.GameStudio.Helpers;
using Stride.GameStudio.Layout;
using Stride.GameStudio.Logs;
using Stride.GameStudio.Plugin;
using Stride.GameStudio.Services;
using Stride.GameStudio.View;
using Stride.GameStudio.ViewModels;
using Stride.Graphics;
using Stride.Shaders.Compiler;
using EditorSettings = Stride.Core.Assets.Editor.Settings.EditorSettings;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace Stride.GameStudio;

public static partial class Program
{
    private static App app;
    private static IntPtr windowHandle;
    private static bool terminating;
    private static Dispatcher mainDispatcher;
    private static RenderDocManager renderDocManager;
    private static readonly ConcurrentQueue<string> LogRingbuffer = new();
    private static bool enableThumbnailServices = true;
    private static bool resetGraphicsApiPreference;
    private static bool launcherNotified;
    // --safe-mode, or chosen after a start that died while plugins were loading: only the plugins of Stride load
    private static bool safeMode;
    // The AutoTesting host drives the editor itself: no marker, no question at startup
    private static bool offerSafeMode = true;
    private static Mutex instanceMutex;
    private static readonly string AppDllPath = typeof(Program).Assembly.Location;

    // Startup checkpoints for the AutoTesting runner, which hosts us and collects the file; off otherwise.
    private static string? diagLogPath;
    private static void DiagLog(string message)
    {
        if (diagLogPath is null) return;
        try { System.IO.File.AppendAllText(diagLogPath, $"{DateTime.UtcNow:HH:mm:ss.fff} [tid={Thread.CurrentThread.ManagedThreadId}] GS: {message}\n"); }
        catch { /* best-effort */ }
    }

    // A crash before Run's own handler exists (the module initializers, the NuGet resolver's restore, the JIT of Main),
    // typically an assembly missing from the install, would otherwise kill the process with nothing on screen.
    // Ordered before the resolver's initializer; user32 because anything else would need the resolver that just failed.
    [Stride.Core.ModuleInitializer(int.MinValue)]
    internal static void ArmStartupFailureDialog()
    {
        if (Assembly.GetEntryAssembly() == typeof(Program).Assembly)
            AppDomain.CurrentDomain.UnhandledException += StartupFailureDialog;
    }

    private static void StartupFailureDialog(object sender, UnhandledExceptionEventArgs e)
    {
        MessageBoxW(IntPtr.Zero, $"Stride Game Studio failed to start.\n\n{e.ExceptionObject}", "Stride", 0x10 /* MB_ICONERROR */);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [STAThread]
    public static void Main()
    {
        // Surface a recorded --graphics-api startup error and exit.
        if (GraphicsApiSelector.StartupError is { } graphicsApiError)
        {
            MessageBox.Show(graphicsApiError, "Stride", MessageBoxButton.OK, MessageBoxImage.Error);
            Environment.Exit(1);
        }

        // The persisted graphics API preference isn't staged in this build: offer to fall back
        // and reset the setting, so the user isn't stuck in a fail-at-launch loop.
        if (GraphicsApiHostResolver.UnavailablePreference is { } unavailableApi)
        {
            var fallback = GraphicsApiHostResolver.FallbackApi;
            var choice = MessageBox.Show(
                $"Graphics API '{unavailableApi}' (from Game Studio settings) is not available in this build.\n\nContinue with '{fallback}' and reset the setting to Default?",
                "Stride", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (choice != MessageBoxResult.Yes)
                Environment.Exit(1);
            GraphicsApiHostResolver.UseFallback();
            resetGraphicsApiPreference = true;
        }

        Run(Environment.GetCommandLineArgs().Skip(1).ToList());
    }

    /// <summary>
    /// Editor entry point body. <paramref name="appHosted"/> fires after
    /// <c>InitializeComponent</c> and before <c>app.Run</c>, giving the AutoTesting runner
    /// access to the WPF Application + dispatcher. <paramref name="diagLogPath"/> receives the startup checkpoints.
    /// </summary>
    public static void Run(IList<string> args, Action<Application, Dispatcher>? appHosted = null, string? diagLogPath = null)
    {
        Program.diagLogPath = diagLogPath;
        offerSafeMode = appHosted == null;
        DiagLog($"Run entered. args=[{string.Join(", ", args)}]");
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= StartupFailureDialog;
        ShaderCorpusCapture.Enable();

        // The managed handlers above can't see a native access violation (native interop, GPU drivers) — it kills
        // the process first. Arm the native handler so such a crash is captured and offered to the reporter too.
        Stride.CrashReport.NativeCrashReporting.Install("GameStudio");
        // The errors Game Studio recovers from are offered to the reporter too; it marks those the code of the project threw
        NonFatalErrorReporting.Initialize("GameStudio", StrideVersion.NuGetVersion, Stride.Core.Reflection.AssemblyContainer.IsLoadedByContainer);
        // Sweep crash-routing dirs left by previous sessions.
        CompilerCrashRouting.PruneStaleSessions();
        // Lets the launcher see us during uninstall even when we run as a dotnet process (see HostInstanceMutex).
        instanceMutex = HostInstanceMutex.Hold(AppContext.BaseDirectory);
        // One taskbar identity per install, whether we run as our apphost or re-executed under dotnet.exe (which the
        // taskbar would otherwise show as ".NET Host"). Installs stay separate, runtimes of one install merge.
        if (OperatingSystem.IsWindows())
            HostedWindowIdentity.Install("Stride.GameStudio." + DotNetHostSelector.PathHash(AppContext.BaseDirectory), $"Stride Game Studio {StrideGameStudio.EditorVersion}", System.IO.Path.ChangeExtension(AppDllPath, ".exe"));
        if (IntPtr.Size == 4)
        {
            MessageBox.Show("Stride GameStudio requires a 64bit OS to run.", "Stride", MessageBoxButton.OK, MessageBoxImage.Error);
            Environment.Exit(1);
        }

        // We use MRU of the current version only when we're trying to reload last session.
        var mru = RecentSessionsSettings.CreateMostRecentlyUsedFiles();

        // The settings translate their names when their class is first used: the language comes first, read from the file
        InitializeLanguageSettings(EditorLanguageSettings.Read(EditorPath.EditorConfigPath));
        EditorSettings.Initialize();
        // The theme of this editor (the Avalonia editor has its own)
        Stride.Core.Presentation.Themes.ThemesSettings.Initialize();
        Stride.Core.Presentation.Themes.ThemesSettings.ThemeName.ChangesValidated += (s, e) => EditorSettings.NeedRestart = true;
        if (resetGraphicsApiPreference)
        {
            EditorSettings.GraphicsApi.SetValue(EditorSettings.GraphicsApiDefault);
            EditorSettings.Save();
        }
        // Source levels of the global loggers, before anything creates them.
        foreach (var (module, level) in EditorSettings.GetModuleLevels(EditorSettings.SourceModuleLevels))
            GlobalLogger.SetModuleLevel(module, level);
        Thread.CurrentThread.Name = "Main thread";

        try
        {
            var startupSessionPath = StrideEditorSettings.StartupSession.GetValue();
            var lastSessionPath = EditorSettings.ReloadLastSession.GetValue() ? mru.MostRecentlyUsedFiles.FirstOrDefault() : null;
            var initialSessionPath = !UPath.IsNullOrEmpty(startupSessionPath) ? startupSessionPath : lastSessionPath?.FilePath;

            // Handle arguments. Options are recorded for a restart as they are recognised (see RestartArgs).
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == "/LauncherWindowHandle")
                {
                    Forward(args[i], args[i + 1]);
                    windowHandle = new IntPtr(long.Parse(args[++i]));
                }
                else if (args[i] == "/NewProject")
                {
                    sessionArgs.Add(args[i]);
                    initialSessionPath = null;
                }
                else if (args[i] == "/DebugEditorGraphics")
                {
                    Forward(args[i]);
                    StrideConfig.GraphicsDebugMode = true;
                }
                else if (args[i] == "--graphics-api")
                {
                    // Consumed at startup by GraphicsApiSelector; skip the following value here.
                    Forward(args[i], args[i + 1]);
                    i++;
                }
                else if (args[i] == "/DisableThumbnails")
                {
                    Forward(args[i]);
                    enableThumbnailServices = false;
                }
                else if (args[i] == "--safe-mode")
                {
                    Forward(args[i]);
                    safeMode = true;
                }
                else if (args[i] == "/DisablePreview")
                {
                    Forward(args[i]);
                    GameStudioPreviewService.DisablePreview = true;
                }
#if STRIDE_GRAPHICS_API_DIRECT3D12
                else if (args[i] == "/PixGpuCapturer")
                {
                    Forward(args[i]);
                    WinPixNative.LoadPixGpuCapturer();
                }
#endif
                else if (args[i] == "/RenderDoc")
                {
                    // TODO: RenderDoc is not working here (when not in debug)
                    Forward(args[i]);
                    GameStudioPreviewService.DisablePreview = true;
                    renderDocManager = new RenderDocManager();
                    renderDocManager.Initialize();
                }
                else if (args[i] == "/RecordEffects")
                {
                    Forward(args[i], args[i + 1]);
                    GameStudioBuilderService.GlobalEffectLogPath = args[++i];
                }
                else if (args[i] == DotNetHostSelector.FrameworkArg && i + 1 < args.Count)
                {
                    // Consumed by DotNetHostSelector; skip the following value here.
                    Forward(args[i], args[i + 1]);
                    i++;
                }
                else if (args[i] == DotNetHostSelector.RelaunchedArg)
                {
                    // Consumed by DotNetHostSelector; a restarted editor decides its host again, so not forwarded.
                }
                else
                {
                    sessionArgs.Add(args[i]);
                    initialSessionPath = args[i];
                }
            }

            // The session, or the .NET SDK it must use here, may need another .NET major than we run on: re-execute on
            // it before any window. The AutoTesting host stays put.
            if (appHosted == null)
            {
                var hostDecision = ResolveHost(UPath.IsNullOrEmpty(initialSessionPath) ? null : initialSessionPath.ToOSPath(), args);
                if (hostDecision.Kind == DotNetHostSelector.DecisionKind.Relaunch)
                {
                    StartRelaunched(hostDecision, args);
                    return;
                }
                if (hostDecision.Kind == DotNetHostSelector.DecisionKind.Missing)
                    initialSessionPath = null;
            }
            // Announced from the start, in the process that stays (not one that re-executed above): opening the solution
            // again, from Visual Studio for one, brings this Game Studio to the front while it is still starting.
            if (!UPath.IsNullOrEmpty(initialSessionPath))
                GameStudioSession.Announce(initialSessionPath.ToOSPath());
            // Past the host decision: these read the graphics API, i.e. load the staged graphics assembly.
            EditorPath.EditorTitle = StrideGameStudio.EditorNameWithGraphicsApi;
            EditorPath.EditorEnvironment = StrideGameStudio.EditorEnvironment;
            RuntimeHelpers.RunModuleConstructor(typeof(Asset).Module.ModuleHandle);

            //listen to logger for crash report
            GlobalLogger.GlobalMessageLogged += GlobalLoggerOnGlobalMessageLogged;
            // Keep warnings and errors for the Editor tab of the Output panel, which does not exist yet
            GlobalLogBuffer.Instance.Start();
            // Route GlobalLogger output to the debugger's output pane (no-op in Release), as configured
            // by the Logging editor settings: Warning+ by default, since Info/Verbose volume slows the
            // debugger noticeably, with the graphics modules in full for validation layer messages.
            var debugPaneListener = new DebugLogListener { MinimumLevel = EditorSettings.DebugOutputLevel.GetValue() };
            foreach (var (module, level) in EditorSettings.GetModuleLevels(EditorSettings.DebugOutputModuleLevels))
                debugPaneListener.ModuleLevels[module] = level;
            GlobalLogger.GlobalMessageLogged += debugPaneListener;

            mainDispatcher = Dispatcher.CurrentDispatcher;
            mainDispatcher.InvokeAsync(() =>
            {
                // Surface startup failures that escape Startup before its first await, instead of
                // leaving the dispatcher pumping with no window.
                try
                {
                    Startup(initialSessionPath);
                }
                catch (Exception ex)
                {
                    HandleException(ex, 0);
                }
            });

            using (new WindowManager(mainDispatcher))
            {
                app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.DispatcherUnhandledException += (sender, eventArgs) =>
                {
                    eventArgs.Handled = true;
                    if (TryRestartAfterRenderThreadFailure(eventArgs.Exception))
                        return;
                    // The games are gone and the studio restarts: a UI call into a dead game is not a crash
                    if (GraphicsDeviceLoss.Occurred)
                    {
                        GlobalLogger.GetLogger("GameStudio").Warning("Exception ignored after the graphics device loss.", eventArgs.Exception);
                        return;
                    }
                    HandleException(eventArgs.Exception, 0);
                };

                app.InitializeComponent();
                appHosted?.Invoke(app, mainDispatcher);
                DiagLog("calling app.Run");
                app.Run();
                DiagLog("app.Run returned");
            }

            renderDocManager?.RemoveHooks();
        }
        catch (Exception e)
        {
            HandleException(e, 0);
        }
    }

    private static void GlobalLoggerOnGlobalMessageLogged(ILogMessage logMessage)
    {
        if (logMessage.Type < LogMessageType.Warning) return;

        LogRingbuffer.Enqueue(logMessage.ToString());
        while (LogRingbuffer.Count > 50)
        {
            LogRingbuffer.TryDequeue(out var msg);
        }
    }

    // Exit code after a crash was reported; 1 is a startup refusal
    private const int CrashExitCode = 2;

    private sealed record CrashReportArgs(int Location, Exception Exception, string[] Log, string ThreadName,
        int ThreadId, System.Collections.Generic.IReadOnlyList<Stride.CrashReport.StoredThread> Threads);
    private static void CrashReport(object data)
    {
        var args = (CrashReportArgs)data;

        //Stop the game studio rendering thread
        mainDispatcher?.InvokeAsync(() => Thread.CurrentThread.Join());

        CrashReportHelper.SendReport(args.Exception, args.Location, args.Log, args.ThreadName, args.ThreadId, args.Threads);

        //Make sure we stop now.. more exceptions might come but we just grab the first one
        Environment.Exit(CrashExitCode);
    }

    // Windows swaps a window that stops pumping messages for a "(Not responding)" ghost whose X offers to kill the
    // process. Off for the crash freeze and the render thread failure only; process-wide and irreversible, so never earlier.
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void DisableProcessWindowsGhosting();

    private static void HandleException(Exception exception, int location)
    {
        if (exception == null) return;
        if (exception is OperationCanceledException) return; // a cancelled operation isn't a crash

        //prevent multiple crash reports
        if (terminating) return;
        terminating = true;

        // The UI thread stops pumping for as long as the crash reporter is up. Without this, the frozen window would
        // turn into a "(Not responding)" ghost that lets the user kill the process mid-report (and mid-dump).
        if (OperatingSystem.IsWindows())
        {
            try { DisableProcessWindowsGhosting(); } catch { /* cosmetic */ }
        }

        // In case assembly resolve was not done yet, disable it altogether
        NuGetAssemblyResolver.DisableAssemblyResolve();

        // Snapshot the other threads on the faulting thread, before it blocks below (the crashing thread's stack is in the exception).
        var threads = Stride.CrashReport.ThreadSnapshot.CaptureAtCurrentThread(out var crashedThreadId, out var crashedThreadName);

        var englishCulture = new CultureInfo("en-US");
        var crashLogThread = new Thread(CrashReport) { CurrentUICulture = englishCulture, CurrentCulture = englishCulture };
        crashLogThread.SetApartmentState(ApartmentState.STA);
        crashLogThread.Start(new CrashReportArgs(location, exception, LogRingbuffer.ToArray(), crashedThreadName,
            crashedThreadId, threads));
        crashLogThread.Join();
    }

    [SecurityCritical]
    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.IsTerminating)
        {
            HandleException(e.ExceptionObject as Exception, 1);
        }
    }

    private static async void Startup(UFile initialSessionPath)
    {
        try
        {
            var serviceProvider = InitializeServiceProvider();

            try
            {
                // The SDK of the session that this process's major loads, as the host decision expected
                PackageSessionPublicHelper.FindAndSetMSBuildVersion(UPath.IsNullOrEmpty(initialSessionPath)
                    ? Environment.CurrentDirectory
                    : System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(initialSessionPath.ToOSPath())));
            }
            catch (Exception e)
            {
                var message = "Could not find a compatible version of MSBuild.\r\n\r\n" +
                              "Check that you have a valid installation with the required workloads, or go to [www.visualstudio.com/downloads](https://www.visualstudio.com/downloads) to install a new one.\r\n" +
                              $"Also make sure you have the latest [.NET {PackageSessionPublicHelper.NetMajorVersion} SDK](https://dotnet.microsoft.com/) \r\n\r\n" +
                              e;
                await serviceProvider.Get<IDialogService>().MessageBoxAsync(message, Core.Presentation.Services.MessageBoxButton.OK, Core.Presentation.Services.MessageBoxImage.Error);
                app.Shutdown();
                return;
            }

            // The last start died while plugins were loading: offer safe mode once, before any session loads (the question
            // replaces the one about the startup session that failed to load)
            if (offerSafeMode && serviceProvider.Get<IAssetsPluginService>() is PluginService { LoadingMarker: { } marker } plugins && marker.FindLeftBehind().Count > 0)
            {
                if (await marker.OfferSafeModeAsync(serviceProvider.Get<IDialogService>()) && !safeMode)
                {
                    safeMode = true;
                    plugins.SafeMode = true;
                    Forward("--safe-mode");
                }
                InternalSettings.LoadingStartupSession.SetValue(false);
                InternalSettings.Save();
            }

            // We use a MRU that contains the older version projects to display in the editor
            var mru = RecentSessionsSettings.CreateMostRecentlyUsedFiles();
            var editor = new GameStudioViewModel(serviceProvider, mru);
            AssetsPlugin.RegisterPlugin(typeof(StrideDefaultAssetsWpfPlugin));
            var strideEditorPlugin = (StrideEditorPlugin)AssetsPlugin.RegisterPlugin(typeof(StrideEditorPlugin));
            strideEditorPlugin.EnableThumbnailService = enableThumbnailServices;

            // Attempt to load the startup session, if available
            if (!UPath.IsNullOrEmpty(initialSessionPath))
            {
                var sessionLoaded = await editor.OpenInitialSession(initialSessionPath);
                if (sessionLoaded == true)
                {
                    var mainWindow = new GameStudioWindow(editor);
                    Application.Current.MainWindow = mainWindow;
                    WindowManager.ShowMainWindow(mainWindow);
                    CompilerCrashRouting.SetOwnerWindow(GetWindowHandle(mainWindow));
                    return;
                }
                // The session asked for did not load (cancelled or failed): exit instead of offering another one,
                // once the user has closed the windows that report why.
                await WaitForWindowsClosedAsync();
                app.Shutdown();
                return;
            }

            // No session successfully loaded, open the new/open project window
            bool? completed;
            // The user might cancel after chosing a template to instantiate, in this case we'll reopen the window
            while (true)
            {
                var startupWindow = new ProjectSelectionWindow
                {
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = true,
                };
                var viewModel = new NewOrOpenSessionTemplateCollectionViewModel(serviceProvider, editor.RecentFiles.Select(x => x.FilePath), editor.RemoveRecentFile);
                startupWindow.Templates = viewModel;
                startupWindow.ShowDialog();
                viewModel.Destroy();

                // The user selected a template to instantiate
                if (startupWindow.NewSessionParameters != null)
                {
                    // Clean existing entry in the MRU data
                    var directory = startupWindow.NewSessionParameters.OutputDirectory;
                    var name = startupWindow.NewSessionParameters.OutputName;
                    var mruData = MRUAdditionalDataLayouts.CreateCollection();
                    mruData.RemoveFile(UFile.Combine(UDirectory.Combine(directory, name), new UFile(name + SessionViewModel.SolutionExtension)));

                    completed = await editor.NewSession(startupWindow.NewSessionParameters);
                }
                // The user selected a path to open
                else if (startupWindow.ExistingSessionPath != null)
                {
                    // Same host check as at startup, now that the session is known.
                    var sessionPath = startupWindow.ExistingSessionPath.ToOSPath();
                    var restartArgs = RestartArgs(sessionPath, newProject: false);
                    var hostDecision = ResolveHost(sessionPath, restartArgs);
                    if (hostDecision.Kind == DotNetHostSelector.DecisionKind.Relaunch)
                    {
                        StartRelaunched(hostDecision, restartArgs);
                        app.Shutdown();
                        return;
                    }
                    // The missing runtime or SDK was reported; nothing was loaded, so back to the window.
                    if (hostDecision.Kind == DotNetHostSelector.DecisionKind.Missing)
                        continue;
                    // MSBuild was loaded before the session was known (the templates need it): a session whose global.json
                    // picks another SDK opens in a new Game Studio, which loads that SDK's MSBuild
                    if (!PackageSessionPublicHelper.IsLoadedMSBuildFor(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(sessionPath))))
                    {
                        Restart(sessionPath);
                        app.Shutdown();
                        return;
                    }
                    completed = await editor.OpenSession(startupWindow.ExistingSessionPath);
                }
                // The user cancelled from the new/open project window, so exit the application
                else
                {
                    completed = true;
                }
                break;
            }

            if (completed != true)
            {
                await WaitForWindowsClosedAsync();

                // When a project has been partially loaded, it might already have initialized some plugin that could conflict with
                // the next attempt to start something. Better start the application again.
                Restart(null);
                app.Shutdown();
                return;
            }

            if (editor.Session != null)
            {
                // If a session was correctly loaded, show the main window
                var mainWindow = new GameStudioWindow(editor);
                Application.Current.MainWindow = mainWindow;
                WindowManager.ShowMainWindow(mainWindow);
                CompilerCrashRouting.SetOwnerWindow(GetWindowHandle(mainWindow));
            }
            else
            {
                // Otherwise, exit.
                app.Shutdown();
            }
        }
        catch (Exception ex)
        {
            // Don't shut down silently — report the failure so the user sees what went wrong.
            HandleException(ex, 0);
        }
    }

    private static Task WaitForWindowsClosedAsync()
    {
        var windowsClosed = new List<Task>();
        foreach (var window in Application.Current.Windows.Cast<Window>().Where(x => x.IsLoaded))
        {
            var tcs = new TaskCompletionSource<int>();
            window.Unloaded += (s, e) => tcs.SetResult(0);
            windowsClosed.Add(tcs.Task);
        }
        return Task.WhenAll(windowsClosed);
    }

    /// <summary>
    /// Starts a new editor for <paramref name="sessionPath"/> (or for the new-project window, or with the current
    /// session arguments when neither is asked), on the .NET major that session needs. The caller shuts this one down.
    /// </summary>
    internal static void Restart(string sessionPath, bool newProject = false)
    {
        var args = RestartArgs(sessionPath, newProject);
        // Against our own build's major, not the one we may already have been re-executed on.
        var decision = DotNetHostSelector.ResolveFor(AppDllPath, DotNetHostSelector.ReadNativeMajor(AppDllPath), sessionPath, args);
        Start(decision.Kind == DotNetHostSelector.DecisionKind.Relaunch
            ? DotNetHostSelector.RelaunchStartInfo(AppDllPath, decision.Major, args, decision.Install)
            : DotNetHostSelector.NativeStartInfo(AppDllPath, args));
    }

    private static void StartRelaunched(DotNetHostSelector.Decision decision, IEnumerable<string> args)
        => Start(DotNetHostSelector.RelaunchStartInfo(AppDllPath, decision.Major, args, decision.Install));

    private static void Start(ProcessStartInfo startInfo)
    {
        // dotnet.exe is a console program; started from a GUI process it would get a console window of its own.
        startInfo.CreateNoWindow = true;
        Process.Start(startInfo);
    }

    // Host decision for a session; a missing runtime or SDK is reported here, once.
    private static DotNetHostSelector.Decision ResolveHost(string sessionPath, IEnumerable<string> args)
    {
        var decision = DotNetHostSelector.ResolveFor(AppDllPath, Environment.Version.Major, sessionPath, args);
        if (decision.Kind == DotNetHostSelector.DecisionKind.Missing)
            MessageBox.Show(decision.Reason, "Stride", MessageBoxButton.OK, MessageBoxImage.Warning);
        return decision;
    }

    // The options the argument loop recognised, in order, and apart from them the session tokens (a path, /NewProject).
    private static readonly List<(string Option, string Value)> forwardedArgs = [];
    private static readonly List<string> sessionArgs = [];

    private static void Forward(string option, string value = null) => forwardedArgs.Add((option, value));

    // The command line for a new editor process: the recognised options (the launcher handshake dropped once
    // answered), then the session: the one given, or the current one when neither a path nor a new project is asked.
    private static List<string> RestartArgs(string sessionPath, bool newProject)
    {
        var result = new List<string>();
        foreach (var (option, value) in forwardedArgs)
        {
            if (launcherNotified && option.StartsWith("/Launcher"))
                continue;
            result.Add(option);
            if (value != null)
                result.Add(value);
        }
        if (sessionPath != null)
            result.Add(sessionPath);
        else if (newProject)
            result.Add("/NewProject");
        else
            result.AddRange(sessionArgs);
        return result;
    }

    private static IViewModelServiceProvider InitializeServiceProvider()
    {
        // TODO: this should be done elsewhere
        var dispatcherService = new DispatcherService(Dispatcher.CurrentDispatcher);
        var dialogService = new StrideDialogService(dispatcherService, StrideGameStudio.EditorName);
        // The plugins switched off per session are the user's, in the internal settings both editors read
        // (and safe mode, and the marker of a start that dies while plugins load, beside the user's settings); so are the
        // extensions the user installed, which every session loads (none in the AutoTesting host)
        var pluginService = new PluginService
        {
            DisabledCompanions = DisabledEditorCompanionStore.CreateDefault(),
            SafeMode = safeMode,
            LoadingMarker = offerSafeMode ? PluginLoadingMarker.CreateDefault() : null,
            Extensions = offerSafeMode ? EditorExtensionService.CreateDefault() : null,
        };
        var services = new List<object>
        {
            new DispatcherService(Dispatcher.CurrentDispatcher),
            dialogService,
            pluginService,
            // Build project and Start project, with the editor's crash reporter
            new MSBuildGameProjectBuilder(new BuildCrashRouting()),
            new GameProcessLauncher(),
        };
        if (renderDocManager != null)
        {
            services.Add(renderDocManager);
            // The cubemap capture and the light probe computation of the scene editor capture a RenderDoc frame
            services.Add(new RenderDocFrameCaptureService(renderDocManager));
        }
        var serviceProvider = new ViewModelServiceProvider(services);
        return serviceProvider;
    }

    private static void InitializeLanguageSettings(SupportedLanguage language)
    {
        TranslationManager.Instance.RegisterProvider(new GettextTranslationProvider(typeof(Program).Assembly));
        TranslationManager.Instance.CurrentLanguage = language.GetCulture();
    }

    internal static void NotifyGameStudioStarted()
    {
        if (windowHandle != IntPtr.Zero)
        {
            NativeHelper.SendMessage(windowHandle, NativeHelper.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        launcherNotified = true;
    }

    /// <summary>
    /// Gets the native handle of a shown window, or zero when it has none.
    /// </summary>
    private static nint GetWindowHandle(Window window)
    {
        try
        {
            return new System.Windows.Interop.WindowInteropHelper(window).Handle;
        }
        catch
        {
            // No owner: the reporter opens as a plain top-level window
            return 0;
        }
    }
}
