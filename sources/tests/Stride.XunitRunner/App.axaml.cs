// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Stride.XunitRunner.ViewModels;
using Stride.XunitRunner.Views;

namespace Stride.XunitRunner;

public partial class App : Avalonia.Application
{
    internal readonly CancellationTokenSource cts = new();

    // Callbacks are process-wide (each runner instance toggles the same per-platform GameTestBase
    // state). Static so desktop Main and Android MainActivity assign them the same way — no need
    // for per-instance injection at App.Configure time.
    public static Action<bool>? SetInteractiveMode;
    public static Action<bool>? SetForceSaveImage;
    public static Action<string?>? SetRenderDocMode;
    public static Action<Action<ImageCompareResult>>? SubscribeImageComparison;

    // Android has no entry assembly; the per-project MainActivity (injected by the Tests SDK
    // into each test assembly) sets this so test discovery knows where to look. Public because
    // the setter lives in the test assembly, not in Stride.XunitRunner.
    public static System.Reflection.Assembly? TestAssembly;

    // When set (by Android MainActivity reading the launch Intent), Avalonia still loads its
    // single-view UI for hosting the Stride game surfaces, but RunAll fires immediately and
    // the process exits with the failed-test count when complete. Driven by:
    //   adb shell am start --es xunit_command run --ez xunit_exit_on_complete true
    public static bool HeadlessMode;

    // Optional vstest --filter expression for headless runs (Android/iOS launcher reads it from
    // the launch Intent: --es xunit_filter "<expr>"). Null/empty runs the whole suite.
    public static string? HeadlessFilter;

    // Optional --repeat N: run the filtered set up to N times, stop on first failed iteration.
    // String so empty/missing == default 1 (parsed in RunHeadless).
    public static string? HeadlessRepeat;

    // SingleView VM kept here so MainActivity can drive a headless run after Avalonia init
    // (in Avalonia 12 the lifetime starts in the custom Application class, well before
    // MainActivity.OnCreate gets a chance to read the launch Intent).
    private static MainViewModel? singleViewVm;

    // Set by MainView on attach. Android MainActivity invokes this on back gesture so narrow-mode
    // detail view backs to the list instead of closing the app. Returns true when handled.
    public static Func<bool>? HandleBackRequest;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel
            {
                Tests =
                {
                    SetInteractiveMode = SetInteractiveMode,
                    SetForceSaveImage = SetForceSaveImage,
                    SetRenderDocMode = SetRenderDocMode,
                }
            };
            // Subscribe once for the process lifetime; the launcher wires this to
            // ImageTester.ImageComparisonCompleted.
            SubscribeImageComparison?.Invoke(vm.Tests.OnImageComparison);
            desktop.MainWindow = new MainWindow { Title = ComputeWindowTitle(), DataContext = vm };
            desktop.MainWindow.Closed += (_, __) => cts.Cancel();
            desktop.MainWindow.Show();
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            var vm = new MainViewModel
            {
                Tests =
                {
                    SetInteractiveMode = SetInteractiveMode,
                    SetForceSaveImage = SetForceSaveImage,
                    SetRenderDocMode = SetRenderDocMode,
                }
            };
            SubscribeImageComparison?.Invoke(vm.Tests.OnImageComparison);
            // don't remove; also used by visual designer.
            singleViewPlatform.MainView = new MainView { DataContext = vm };
            singleViewVm = vm;
            // HeadlessMode may already be set by Android Application init (process-restart with
            // intent extras still in the launch state); MainActivity also calls this after reading
            // a fresh Intent, so we handle both ordering paths.
            TryStartHeadlessRun();
        }

        base.OnFrameworkInitializationCompleted();
    }

    // Bypasses TestsViewModel — its single-assembly discovery (App.TestAssembly = entry) misses
    // inner suites in the Combined host. RunHeadless walks every loaded *.Tests assembly and
    // honours --filter (we forward HeadlessFilter as the args RunHeadless's ParseVstestFilter
    // expects). The try/catch keeps a crash from being swallowed as an unobserved Task
    // exception — without it the process stays alive until CI's inactivity guard fires.
    public static void TryStartHeadlessRun()
    {
        if (!HeadlessMode || singleViewVm is null) return;
        singleViewVm = null;
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var argList = new List<string>();
                if (!string.IsNullOrEmpty(HeadlessFilter)) { argList.Add("--filter"); argList.Add(HeadlessFilter); }
                if (!string.IsNullOrEmpty(HeadlessRepeat)) { argList.Add("--repeat"); argList.Add(HeadlessRepeat); }
                var exit = StrideXunitRunner.RunHeadless(argList.ToArray());
                ExitHeadlessRun(exit);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Headless test run crashed: {ex}");
                ExitHeadlessRun(2);
            }
        });
    }

    private static void ExitHeadlessRun(int exitCode)
    {
#if ANDROID
        // libc exit() runs the emulator GL driver's static destructors, which abort on a destroyed
        // mutex and leave a tombstone every run. The host reads results from the TRX, not the exit code.
        Android.OS.Process.KillProcess(Android.OS.Process.MyPid());
#else
        System.Environment.Exit(exitCode);
#endif
    }

    // Build a window title that identifies what this runner instance is testing:
    //   <TestAssembly> — <GraphicsApi> — Stride <Version> [<repoDir>]
    // Pieces are dropped when they can't be resolved so the title stays meaningful even when
    // launched from an unusual layout (NuGet consumer, etc.).
    static string ComputeWindowTitle()
    {
        const string Fallback = "XUnit Runner (Stride)";
        var asm = Assembly.GetEntryAssembly();
        if (asm is null) return Fallback;

        var testName = asm.GetName().Name ?? "tests";
        var path = asm.Location;
        var api = InferGraphicsApi(path);
        var version = InferStrideVersion();
        var repo = InferRepoName(path);

        var sb = new StringBuilder(testName);
        if (api is not null) sb.Append(" — ").Append(api);
        if (version is not null) sb.Append(" — Stride ").Append(version);
        if (repo is not null) sb.Append("  [").Append(repo).Append(']');
        return sb.ToString();
    }

    // A test built for every API has no API in its path: GraphicsApiHostResolver (compiled into it) names the API it
    // loads. A test built for one API is in bin/Tests/<TestProject>/<Platform>-<Api>/<Config>/<asm>.dll, so walk upward
    // looking for the "<Platform>-<Api>" segment.
    static string? InferGraphicsApi(string? path)
    {
        if (AppContext.GetData("Stride.GraphicsApi") is string loadedApi) return loadedApi;
        if (string.IsNullOrEmpty(path)) return null;
        var dir = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(dir))
        {
            var name = Path.GetFileName(dir);
            int dash = name.IndexOf('-');
            if (dash > 0 && (name.StartsWith("Windows-") || name.StartsWith("macOS-")
                || name.StartsWith("Linux-") || name.StartsWith("Android-")
                || name.StartsWith("iOS-")))
                return name[(dash + 1)..];
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    // Pick up the Stride.Foundation assembly's informational version (the dev1/dev2 suffix is
    // useful, plain Version drops it). The Stride.Foundation assembly is loaded by the entry assembly
    // during test discovery, which happens before the window is shown.
    static string? InferStrideVersion()
    {
        var strideAsm = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "Stride.Foundation");
        if (strideAsm is null) return null;
        var info = strideAsm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return info ?? strideAsm.GetName().Version?.ToString();
    }

    // Walk up from the binary looking for a .git entry (worktrees use a .git FILE, not a
    // directory). The containing directory name is the repo "name" — works for renamed
    // clones and worktrees alike (e.g. "stride2", "stride-worktree1").
    static string? InferRepoName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var dir = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(dir))
        {
            var gitPath = Path.Combine(dir, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
                return Path.GetFileName(dir);
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }
}
