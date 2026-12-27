// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AvalonDock.Layout;
using Stride.Assets.Editor.EntityFactories;
using Stride.Assets.Editor.Templates;
using Stride.Assets.Editor.ViewModels;
using Stride.Assets.Editor.ViewModels.Preview;
using Stride.Assets.Models;
using Stride.Assets.Presentation.AssetEditors.EntityHierarchyEditor.ViewModels;
using Stride.Assets.Presentation.AssetEditors.GameEditor.Services;
using Stride.GameStudio.AssetsEditors;
using Stride.Core.Assets.Editor.Components.TemplateDescriptions;
using Stride.Core.Assets.Editor.Components.TemplateDescriptions.Views;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.View;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.Services;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Quantum;
using Stride.Core.Presentation.Controls;
using Stride.Core.Presentation.Quantum.ViewModels;
using Stride.Core.Presentation.Services;
using Stride.Core.Serialization;
using Stride.Editor.Build;
using Stride.Editor.EditorGame.Game;
using Stride.Editor.Preview;
using Stride.Engine;
using Stride.GameStudio.ViewModels;
using Stride.Rendering;
using System.Numerics;

namespace Stride.GameStudio.AutoTesting;

/// <summary>
/// Loads the test DLL, polls for a settled WPF window, runs the chosen <see cref="IUITest"/>
/// fixture, and provides the <see cref="IUITestContext"/> impl (waits + WGC capture).
/// </summary>
internal sealed class UITestHost
{
    // Output dir suffix is the runtime monitor DPI percentage so per-DPI captures stay separate
    // (baselines are likewise stored under tests/editor/Stride.Editor.Wpf.Tests/baselines/dpi<N>/). The runner detects
    // DPI at startup via GetDpiForMonitor(MDT_EFFECTIVE_DPI), which returns the user-set scale
    // factor regardless of process DPI-awareness.
    private const string OutDirNamePrefix = "ui-test-out-dpi";
    private const string ScreenshotsDir = "screenshots";
    private const string DoneFileName = "done.json";
    private const string LogFileName = "log.txt";

    // Window types that indicate the editor has finished startup; transients like
    // WorkProgressWindow are intentionally excluded.
    private static readonly HashSet<string> ReadyWindowTypeNames = new(StringComparer.Ordinal)
    {
        GameStudioWindowNames.GameStudio,
        GameStudioWindowNames.ProjectSelection,
    };

    private readonly Dispatcher dispatcher;
    private readonly string testDllPath;
    private readonly string? testClassName;
    private readonly string outputDir;
    private StreamWriter? logWriter;
    private readonly List<(string Name, float? Threshold)> captures = new();
    // A failed capture doesn't stop the fixture; done.json lists it and the test fails on it
    private readonly List<(string Name, string Error)> failedCaptures = new();
    private string lastSeenWindowsSummary = "";

    public int ExitCode { get; private set; }

    public UITestHost(Dispatcher dispatcher, string testDllPath, string? testClassName)
    {
        this.dispatcher = dispatcher;
        this.testDllPath = testDllPath;
        this.testClassName = testClassName;
        outputDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(testDllPath))!, OutDirNamePrefix + DpiUtil.DetectDpiPercent());
        Directory.CreateDirectory(Path.Combine(outputDir, ScreenshotsDir));
        try { logWriter = new StreamWriter(new FileStream(Path.Combine(outputDir, LogFileName), FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true }; }
        catch (Exception ex) { Console.Error.WriteLine($"UITestHost: failed to open log: {ex.Message}"); }
    }

    public void Start()
    {
        Log($"Start: testDllPath={testDllPath} testClassName={testClassName ?? "(auto)"}");
        var test = LoadTest();
        Log($"Test loaded: {test.GetType().FullName}");
        var ctx = new Context(this);

        // Background polling loop that marshals each window check onto the dispatcher.
        var fired = false;
        Task.Run(async () =>
        {
            await Task.Delay(2000).ConfigureAwait(false);
            for (var i = 0; i < 1500; i++)
            {
                if (fired) return;
                bool ready;
                try { ready = await dispatcher.InvokeAsync(HasReadyWindow).Task.ConfigureAwait(false); }
                catch (Exception ex) { Log($"Poll: InvokeAsync failed: {ex.Message}"); return; }
                if (ready)
                {
                    fired = true;
                    await dispatcher.InvokeAsync(() => RunTest(test, ctx)).Task.ConfigureAwait(false);
                    return;
                }
                await Task.Delay(200).ConfigureAwait(false);
            }
            Log("Poll: gave up after 1500 iterations (~5min).");
        });
    }

    private void CaptureFailed(string name, string error)
    {
        Log($"Capture '{name}' failed: {error}");
        failedCaptures.Add((name, error));
    }

    private void CaptureFailed(string name, Exception ex)
    {
        Log($"Capture '{name}' failed: {ex}");
        failedCaptures.Add((name, $"{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}"));
    }

    private void Log(string message)
    {
        var line = $"{DateTime.UtcNow:HH:mm:ss.fff} {message}";
        Console.Error.WriteLine(line);
        try { logWriter?.WriteLine(line); }
        catch { /* best-effort */ }
    }

    private bool HasReadyWindow()
    {
        var app = Application.Current;
        if (app is null) return false;
        var summary = string.Join(", ", app.Windows.OfType<Window>().Select(w =>
            $"{w.GetType().Name}[Title='{w.Title}'](visible={w.IsVisible},loaded={w.IsLoaded},{w.ActualWidth}x{w.ActualHeight})"));
        if (summary != lastSeenWindowsSummary)
        {
            Log($"windows: {summary}");
            lastSeenWindowsSummary = summary;
        }
        foreach (var win in app.Windows.OfType<Window>())
        {
            if (!win.IsVisible || !win.IsLoaded) continue;
            if (win.ActualWidth < 100 || win.ActualHeight < 100) continue;
            if (!ReadyWindowTypeNames.Contains(win.GetType().Name)) continue;
            Log($"ready: '{win.GetType().Name}' Title='{win.Title}' Size={win.ActualWidth}x{win.ActualHeight}");
            return true;
        }
        return false;
    }

    private IUITest LoadTest()
    {
        var asm = Assembly.LoadFrom(testDllPath);
        var candidates = asm.GetTypes()
            .Where(t => t.GetCustomAttribute<UITestAttribute>() is not null)
            .ToList();
        if (candidates.Count == 0)
            throw new InvalidOperationException($"No [UITest] class found in '{testDllPath}'.");

        Type chosen;
        if (testClassName is not null)
        {
            chosen = candidates.FirstOrDefault(t => t.Name == testClassName || t.FullName == testClassName)
                ?? throw new InvalidOperationException($"No [UITest] class named '{testClassName}' in '{testDllPath}'. Available: {string.Join(", ", candidates.Select(t => t.FullName))}");
        }
        else if (candidates.Count == 1)
        {
            chosen = candidates[0];
        }
        else
        {
            throw new InvalidOperationException($"Multiple [UITest] classes in '{testDllPath}'; pass --test-name to select. Available: {string.Join(", ", candidates.Select(t => t.FullName))}");
        }

        if (!typeof(IUITest).IsAssignableFrom(chosen))
            throw new InvalidOperationException($"[UITest] class {chosen.FullName} must implement IUITest.");

        return (IUITest)Activator.CreateInstance(chosen)!;
    }

    private void RunTest(IUITest test, Context ctx)
    {
        Task.Run(async () =>
        {
            var status = "ok";
            object? exceptionInfo = null;
            try
            {
                await test.Run(ctx);
            }
            catch (Exception ex)
            {
                status = "error";
                exceptionInfo = SerializeException(ex);
                Console.Error.WriteLine(ex);
                ExitCode = 1;
            }
            finally
            {
                WriteDoneJson(status, exceptionInfo);
                ctx.StopGames();
                ctx.ShutdownInternal();
            }
        });
    }

    private void WriteDoneJson(string status, object? exceptionInfo)
    {
        try
        {
            var donePath = Path.Combine(outputDir, DoneFileName);
            // Editor UI drifts nondeterministically; Claude fallback fires only when LPIPS exceeds
            // threshold so cost is bounded.
            var payload = new
            {
                status,
                screenshots = captures.Select(c => new { name = c.Name, threshold = c.Threshold, claudeFallback = true }),
                failedScreenshots = failedCaptures.Select(f => new { name = f.Name, error = f.Error }),
                exception = exceptionInfo,
            };
            File.WriteAllText(donePath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"UITestHost: failed to write done.json: {ex}");
        }
    }

    private static object SerializeException(Exception ex) => new
    {
        type = ex.GetType().FullName,
        message = ex.Message,
        stack = ex.ToString(),
    };

    private sealed class Context : IUITestContext
    {
        private readonly UITestHost host;
        private readonly List<Process> games = new();
        public Context(UITestHost host) { this.host = host; }

        public Task OpenProject() => Task.CompletedTask; // project is loaded by GameStudio's positional-arg path before the test runs

        public Task WaitForAssetBuild() => WaitForQueueDrained("asset-build", () =>
        {
            var session = TryGetSession();
            return session?.ServiceProvider.TryGet<AssetBuilderService>()?.QueuedBuildUnitCount ?? 0;
        });

        public Task WaitForShaders() => WaitForQueueDrained("shader-compile", () =>
        {
            var session = TryGetSession();
            return session?.ServiceProvider.TryGet<GameStudioBuilderService>()?.PendingShaderCompilationCount ?? 0;
        });

        // Thumbnails build on a background queue; panel captures show placeholders unless it is drained.
        // A slow CI machine needs up to 20 s for one thumbnail
        public Task WaitForThumbnails() => WaitForQueueDrained("thumbnails", () =>
        {
            var session = TryGetSession();
            return session?.ServiceProvider.TryGet<Stride.Core.Assets.Editor.Services.IThumbnailService>()?.PendingThumbnailCount ?? 0;
        }, stuckSeconds: 60);

        public Task WaitDispatcherIdle()
        {
            var tcs = new TaskCompletionSource();
            host.dispatcher.BeginInvoke(() => tcs.SetResult(), DispatcherPriority.ApplicationIdle);
            return tcs.Task;
        }

        // ApplicationIdle: the pending window messages, layout and render operations run first
        private Task WaitForWpfPresent() =>
            host.dispatcher.InvokeAsync(WpfRenderThread.CompleteRender, DispatcherPriority.ApplicationIdle).Task;

        public async Task WaitFrames(int n = 1)
        {
            for (var i = 0; i < n; i++)
                await WaitDispatcherIdle();
        }

        public async Task WaitIdle()
        {
            // The queues are empty and no editor game runs until the default scene opens, after the window is loaded
            await WaitForInitialEditors();
            await WaitForAssetBuild();
            await WaitForShaders();
            await WaitForThumbnails();
            await WaitDispatcherIdle();
            await WaitFrames(1);
            await WaitForRendering();
        }

        /// <summary>
        /// Waits for <see cref="Stride.GameStudio.View.GameStudioWindow.InitialEditorsOpened"/>, 120 s at most.
        /// </summary>
        private async Task WaitForInitialEditors()
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            Task? initialEditorsOpened = null;
            while (initialEditorsOpened is null && DateTime.UtcNow < deadline)
            {
                initialEditorsOpened = await host.dispatcher.InvokeAsync(() =>
                    Application.Current?.Windows.OfType<Stride.GameStudio.View.GameStudioWindow>().FirstOrDefault()?.InitialEditorsOpened).Task.ConfigureAwait(false);
                if (initialEditorsOpened is null)
                    await Task.Delay(100).ConfigureAwait(false);
            }
            if (initialEditorsOpened is null)
            {
                host.Log("WaitForInitialEditors: no loaded GameStudioWindow — skipping");
                return;
            }
            var remaining = deadline - DateTime.UtcNow;
            if (await Task.WhenAny(initialEditorsOpened, Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)).ConfigureAwait(false) != initialEditorsOpened)
                host.Log("WaitForInitialEditors: timed out after 120s.");
            else
                host.Log("WaitForInitialEditors: initial editors open");
        }

        public async Task WaitForRendering(int frames = 20, double timeoutSeconds = 30)
        {
            // Snapshot the (game, startFrameCount) pairs on the dispatcher; reading EditorServiceGame
            // state from the WPF UI thread is the safe path. PreviewGame lives on its own thread but
            // its DrawTime.FrameCount property is just an int read.
            var watched = await host.dispatcher.InvokeAsync(EnumerateActiveGames).Task.ConfigureAwait(false);
            if (watched.Count == 0)
            {
                host.Log("WaitForRendering: no active EditorServiceGame instances — skipping");
                return;
            }
            host.Log($"WaitForRendering: watching {watched.Count} game(s) for ≥{frames} frames each (timeout {timeoutSeconds}s)");

            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100).ConfigureAwait(false);
                var allReady = true;
                foreach (var w in watched)
                {
                    int current;
                    try { current = w.Game.DrawTime?.FrameCount ?? w.StartFrame; }
                    catch { continue; }  // game disposed mid-wait — treat as ready (drop from watch list semantically)
                    if (current - w.StartFrame < frames) { allReady = false; break; }
                }
                if (allReady)
                {
                    host.Log($"WaitForRendering: all watched games advanced ≥{frames} frames");
                    return;
                }
            }
            var snapshot = string.Join(", ", watched.Select(w =>
            {
                int? cur; try { cur = w.Game.DrawTime?.FrameCount; } catch { cur = null; }
                return $"{w.Game.GetType().Name}={(cur is null ? "?" : (cur - w.StartFrame).ToString())}";
            }));
            host.Log($"WaitForRendering: timed out after {timeoutSeconds}s — advances {snapshot}");
        }

        private const string AssetPreviewPanel = "AssetPreview";

        private readonly record struct WatchedGame(EditorServiceGame Game, int StartFrame);

        /// <summary>
        /// Walks the session's preview service + open asset-editor list and returns one entry per
        /// running <see cref="EditorServiceGame"/> with its current <see cref="GameTime.FrameCount"/>.
        /// Reflection-based: <c>AssetEditorsManager.assetEditors</c> is private, and
        /// <c>EditorGameController&lt;T&gt;.Game</c> is a protected field — neither is reachable from
        /// the AutoTesting assembly without [InternalsVisibleTo], which we don't need to add for
        /// this read-only diagnostic walk.
        /// </summary>
        private List<WatchedGame> EnumerateActiveGames()
        {
            var list = new List<WatchedGame>();
            var session = TryGetSession();
            if (session is null) return list;

            // Hidden games skip Draw, so their frame count doesn't advance: don't wait for them.

            // 1) Shared asset-preview game (runs on its own STA thread, drives thumbnail rendering).
            var previewSvc = session.ServiceProvider.TryGet<GameStudioPreviewService>();
            if (previewSvc?.PreviewGame is { IsRunning: true, IsEditorHidden: false } previewGame)
                list.Add(new WatchedGame(previewGame, previewGame.DrawTime?.FrameCount ?? 0));

            // 2) Each open asset editor's embedded game.
            if (session.ServiceProvider.TryGet<IAssetEditorsManager>() is not AssetEditorsManager aem) return list;
            foreach (var editorVm in aem.EditorViewModels)
            {
                if (GetEditorGame(editorVm) is { IsRunning: true, IsEditorHidden: false } game)
                    list.Add(new WatchedGame(game, game.DrawTime?.FrameCount ?? 0));
            }
            return list;
        }

        /// <summary>
        /// Returns the running game of the game editor document (e.g. the scene editor) whose asset URL is
        /// <paramref name="idOrTitle"/>, matched like <see cref="SearchTree"/> matches document titles, and
        /// the dispatcher of its thread.
        /// </summary>
        private static (EditorServiceGame Game, Func<Action, Task> InvokeOnGameThread)? FindEditorGame(string idOrTitle)
        {
            var session = TryGetSession();
            if (session?.ServiceProvider.TryGet<IAssetEditorsManager>() is not AssetEditorsManager aem) return null;
            foreach (var editorVm in aem.EditorViewModels)
            {
                if (editorVm is IGameEditorViewModel { GameHost.Controller: { } controller }
                    && GetEditorGame(editorVm) is { IsRunning: true } game
                    && (string.Equals(editorVm.Asset.Url, idOrTitle, StringComparison.Ordinal)
                        || editorVm.Asset.Url.EndsWith("/" + idOrTitle, StringComparison.Ordinal)))
                    return (game, action => controller.InvokeAsync(action));
            }
            return null;
        }

        private static (EditorServiceGame Game, Func<Action, Task> InvokeOnGameThread)? FindPreviewGame()
        {
            if (TryGetSession()?.ServiceProvider.TryGet<GameStudioPreviewService>()?.PreviewGame is not { IsRunning: true } game) return null;
            return (game, action =>
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                game.Script.AddTask(() =>
                {
                    try
                    {
                        action();
                        completion.SetResult();
                    }
                    catch (Exception ex)
                    {
                        completion.SetException(ex);
                    }
                    return Task.CompletedTask;
                });
                return completion.Task;
            });
        }

        /// <summary>
        /// Returns the game of a game editor (scene, prefab or UI), once its game services are initialized.
        /// </summary>
        private static EditorServiceGame? GetEditorGame(IAssetEditorViewModel editor)
        {
            return editor is IGameEditorViewModel { GameHost.Controller: { } controller } ? controller.GetService<WpfEditorGameHostService>()?.EditorGame : null;
        }

        /// <summary>
        /// When <paramref name="idOrTitle"/> is a game editor document, waits until its game has drawn
        /// frames with a back buffer of its window's size, and the GPU has finished them. Until then, the swap
        /// chain shows the old back buffer stretched, and slow renderers (D3D12 on WARP) take seconds per frame.
        /// </summary>
        private async Task WaitForEditorGameResized(string idOrTitle, double timeoutSeconds = 60)
        {
            var editorGame = await host.dispatcher.InvokeAsync(() => idOrTitle == AssetPreviewPanel ? FindPreviewGame() : FindEditorGame(idOrTitle)).Task.ConfigureAwait(false);
            if (editorGame is not var (game, invokeOnGameThread)) return;

            const int RequiredFrames = 2;
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            int? firstFrameAtSize = null;
            var sizes = "unknown";
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var frame = game.DrawTime?.FrameCount ?? 0;
                    var backBuffer = game.GraphicsDevice?.Presenter?.BackBuffer;
                    var hwnd = game.Window?.NativeWindow?.Handle ?? IntPtr.Zero;
                    if (backBuffer is not null && hwnd != IntPtr.Zero && GetClientRect(hwnd, out var rect))
                    {
                        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
                        sizes = $"back buffer {backBuffer.Width}x{backBuffer.Height}, window {width}x{height}";
                        if (backBuffer.Width == width && backBuffer.Height == height)
                        {
                            firstFrameAtSize ??= frame;
                            if (frame - firstFrameAtSize >= RequiredFrames)
                            {
                                // A counted frame is only submitted: the GPU may be several frames behind
                                var gpuWait = Stopwatch.StartNew();
                                await invokeOnGameThread(() => game.GraphicsDevice.WaitForGpuIdle())
                                    .WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)).ConfigureAwait(false);
                                host.Log($"WaitForEditorGameResized: '{idOrTitle}' drew {RequiredFrames} frames at {width}x{height}, then the GPU took {gpuWait.ElapsedMilliseconds} ms to finish");
                                return;
                            }
                        }
                        else
                        {
                            firstFrameAtSize = null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Game disposed mid-wait
                    host.Log($"WaitForEditorGameResized: '{idOrTitle}' stopped: {ex.Message}");
                    return;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
            host.Log($"WaitForEditorGameResized: '{idOrTitle}' timed out after {timeoutSeconds}s ({sizes})");
        }

        /// <summary>
        /// Returns when <paramref name="getCount"/> reads zero on two consecutive idle ticks.
        /// The two-tick rule absorbs the race where one drain seeds the queue from a follow-up.
        /// Gives up after 120 s; with <paramref name="stuckSeconds"/>, throws once the queue hasn't got shorter for that time.
        /// </summary>
        private async Task WaitForQueueDrained(string label, Func<int> getCount, int? stuckSeconds = null)
        {
            const int RequiredStableTicks = 2;
            var deadline = DateTime.UtcNow.AddSeconds(120);
            var stable = 0;
            var previous = int.MaxValue;
            var lastLogged = -1;
            var nextLogAt = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                await WaitDispatcherIdle();
                var count = await host.dispatcher.InvokeAsync(getCount, DispatcherPriority.ApplicationIdle);
                if (stuckSeconds is { } seconds && count < previous)
                    deadline = DateTime.UtcNow.AddSeconds(seconds);
                previous = count;
                if (DateTime.UtcNow >= nextLogAt && count != lastLogged)
                {
                    host.Log($"WaitForQueueDrained('{label}') count={count}");
                    lastLogged = count;
                    nextLogAt = DateTime.UtcNow.AddSeconds(2);
                }
                if (count == 0)
                {
                    if (++stable >= RequiredStableTicks) return;
                }
                else
                {
                    stable = 0;
                }
            }
            if (stuckSeconds is not null)
                throw new TimeoutException($"The '{label}' queue is stuck: {previous} left, and it didn't get shorter in {stuckSeconds}s.");
            host.Log($"WaitForQueueDrained('{label}') timed out after 120s.");
        }

        private static SessionViewModel? TryGetSession()
        {
            var app = Application.Current;
            if (app is null) return null;
            foreach (var w in app.Windows.OfType<Window>())
            {
                if (w.DataContext is GameStudioViewModel gs) return gs.Session;
            }
            return null;
        }

        public async Task Screenshot(string name)
        {
            var window = await host.dispatcher.InvokeAsync(ResolveCaptureWindow).Task.ConfigureAwait(false);
            if (window is null)
            {
                host.CaptureFailed(name, "no window to capture");
                return;
            }
            var (winInfo, hwnd) = await host.dispatcher.InvokeAsync(() =>
                ($"'{window.GetType().Name}' Title='{window.Title}' Size={window.ActualWidth}x{window.ActualHeight}",
                 new WindowInteropHelper(window).Handle)).Task.ConfigureAwait(false);
            host.Log($"Screenshot: capturing {winInfo}");

            // Force a fresh WPF render.
            await host.dispatcher.InvokeAsync(() =>
            {
                window.Activate();
                window.InvalidateVisual();
                window.UpdateLayout();
            }, DispatcherPriority.Normal).Task.ConfigureAwait(false);

            try
            {
                var path = Path.Combine(host.outputDir, ScreenshotsDir, name + ".png");
                if (hwnd == IntPtr.Zero) throw new InvalidOperationException("Window has no HWND yet.");
                await GraphicsCaptureClient.CaptureToPngAsync(hwnd, path, WaitForWpfPresent).ConfigureAwait(false);
                host.captures.Add((name, null));
            }
            catch (Exception ex)
            {
                host.CaptureFailed(name, ex);
            }
        }

        public async Task<bool> WaitForWindow(string windowTypeName, double timeoutSeconds = 120)
        {
            host.Log($"WaitForWindow: '{windowTypeName}' (timeout={timeoutSeconds}s)");
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                var found = await host.dispatcher.InvokeAsync(() =>
                {
                    var app = Application.Current;
                    return app?.Windows.OfType<Window>().Any(w =>
                        w.GetType().Name == windowTypeName && w.IsVisible && w.IsLoaded
                        && w.ActualWidth >= 100 && w.ActualHeight >= 100) ?? false;
                }).Task.ConfigureAwait(false);
                if (found)
                {
                    host.Log($"WaitForWindow: '{windowTypeName}' ready");
                    return true;
                }
                await Task.Delay(200).ConfigureAwait(false);
            }
            host.Log($"WaitForWindow: '{windowTypeName}' timed out after {timeoutSeconds}s");
            return false;
        }

        public async Task<string?> WaitForAnyWindow(string[] windowTypeNames, double timeoutSeconds = 180)
        {
            host.Log($"WaitForAnyWindow: [{string.Join(",", windowTypeNames)}] (timeout={timeoutSeconds}s)");
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                var found = await host.dispatcher.InvokeAsync(() =>
                {
                    var app = Application.Current;
                    if (app is null) return (string?)null;
                    foreach (var name in windowTypeNames)
                    {
                        if (app.Windows.OfType<Window>().Any(w =>
                            w.GetType().Name == name && w.IsVisible && w.IsLoaded
                            && w.ActualWidth >= 100 && w.ActualHeight >= 100))
                            return name;
                    }
                    return null;
                }).Task.ConfigureAwait(false);
                if (found is not null)
                {
                    host.Log($"WaitForAnyWindow: '{found}' ready");
                    return found;
                }
                await Task.Delay(200).ConfigureAwait(false);
            }
            host.Log($"WaitForAnyWindow: none of [{string.Join(",", windowTypeNames)}] within {timeoutSeconds}s");
            return null;
        }

        public async Task<bool> SelectTemplate(Guid templateId, double timeoutSeconds = 30)
        {
            // The template list fills asynchronously after the window shows
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (true)
            {
                if (await TrySelectTemplate(templateId).ConfigureAwait(false))
                    return true;
                if (DateTime.UtcNow >= deadline)
                {
                    host.Log($"SelectTemplate: {templateId} not selected after {timeoutSeconds}s");
                    return false;
                }
                await Task.Delay(500).ConfigureAwait(false);
            }
        }

        private Task<bool> TrySelectTemplate(Guid templateId) =>
            host.dispatcher.InvokeAsync(() =>
            {
                host.Log($"SelectTemplate: {templateId}");
                var app = Application.Current;
                if (app is null) return false;
                var win = app.Windows.OfType<ProjectSelectionWindow>().FirstOrDefault();
                if (win is null) { host.Log("SelectTemplate: ProjectSelectionWindow not found"); return false; }
                var collection = win.Templates;
                if (collection is null) { host.Log("SelectTemplate: ProjectSelectionWindow.Templates is null"); return false; }
                // Templates is the per-group filtered view; full set lives behind RootGroups.
                var candidates = collection.Templates
                    .Concat(collection.RootGroups.SelectMany(g => g.GetTemplatesRecursively()))
                    .ToList();
                var match = candidates.FirstOrDefault(t => t.Id == templateId);
                if (match is null)
                { host.Log($"SelectTemplate: no template with Id={templateId} in {candidates.Count} candidates"); return false; }
                collection.SelectedTemplate = match;
                host.Log($"SelectTemplate: selected '{match.GetType().Name}' (Id={match.Id})");
                return true;
            }).Task;

        public Task<bool> CloseModalWithOk(string windowTypeName) =>
            host.dispatcher.InvokeAsync(() =>
            {
                host.Log($"CloseModalWithOk: '{windowTypeName}'");
                var app = Application.Current;
                if (app is null) return false;
                var win = app.Windows.OfType<Window>().FirstOrDefault(w => w.GetType().Name == windowTypeName);
                if (win is null) { host.Log($"CloseModalWithOk: '{windowTypeName}' not found"); return false; }
                if (win is ModalWindow modal)
                {
                    modal.RequestClose(DialogResult.Ok);
                    host.Log($"CloseModalWithOk: RequestClose(Ok) on '{windowTypeName}'");
                    return true;
                }
                win.Close();
                host.Log($"CloseModalWithOk: Close() on '{windowTypeName}' (not a ModalWindow)");
                return true;
            }).Task;

        public async Task SetWindowSize(string windowTypeName, int width, int height) =>
            await host.dispatcher.InvokeAsync(() =>
            {
                var work = SystemParameters.WorkArea;
                // Clamp to work area so the window stays fully on-screen — partially off-screen
                // windows confuse DWM redirection and break WGC capture downstream.
                var w = Math.Min(width, (int)work.Width);
                var h = Math.Min(height, (int)work.Height);
                host.Log($"SetWindowSize: '{windowTypeName}' → req {width}x{height} clamped {w}x{h} (work={work.Width}x{work.Height})");
                var win = Application.Current?.Windows.OfType<Window>()
                    .FirstOrDefault(w0 => w0.GetType().Name == windowTypeName);
                if (win is null) { host.Log($"SetWindowSize: '{windowTypeName}' not found"); return; }
                win.SetCurrentValue(Window.WindowStateProperty, WindowState.Normal);
                win.SetCurrentValue(Window.SizeToContentProperty, SizeToContent.Manual);
                win.SetCurrentValue(Window.WidthProperty, (double)w);
                win.SetCurrentValue(Window.HeightProperty, (double)h);
                win.SetCurrentValue(Window.LeftProperty, work.Left + Math.Max(0.0, (work.Width - w) / 2.0));
                win.SetCurrentValue(Window.TopProperty, work.Top + Math.Max(0.0, (work.Height - h) / 2.0));
                win.UpdateLayout();
            }, DispatcherPriority.Render).Task.ConfigureAwait(false);

        public async Task CapturePanel(string idOrTitle, string name, int width = 1200, int height = 900, float? threshold = null, string[]? revealProperties = null)
        {
            host.Log($"CapturePanel: id='{idOrTitle}' name='{name}' size={width}x{height}");
            var path = Path.Combine(host.outputDir, ScreenshotsDir, name + ".png");
            LayoutAnchorable? anchorable = null;
            AnchorableState? originalState = null;
            try
            {
                anchorable = await host.dispatcher.InvokeAsync(() => FindAnchorable(idOrTitle)).Task.ConfigureAwait(false);
                if (anchorable is null) { host.CaptureFailed(name, $"panel '{idOrTitle}' not found"); return; }

                originalState = await host.dispatcher.InvokeAsync(() => FloatAnchorable(anchorable, width, height)).Task.ConfigureAwait(false);

                // Let the floating window realize and lay out.
                await WaitDispatcherIdle();
                await Task.Delay(250).ConfigureAwait(false);
                await WaitDispatcherIdle();

                foreach (var property in revealProperties ?? [])
                {
                    if (!await WaitForRevealedProperty(anchorable, property))
                    {
                        host.CaptureFailed(name, $"property '{property}' not found in panel '{idOrTitle}'");
                        return;
                    }
                    await WaitDispatcherIdle();
                }

                // An embedded game (scene editor) must also draw at the new size.
                await WaitForEditorGameResized(idOrTitle);

                var (winInfo, hwnd) = await host.dispatcher.InvokeAsync(() =>
                {
                    var floatWin = FindFloatingWindow(idOrTitle)
                        ?? throw new InvalidOperationException($"Floating window for '{idOrTitle}' not found after Float().");
                    floatWin.UpdateLayout();
                    return ($"'{floatWin.GetType().Name}' Size={floatWin.ActualWidth}x{floatWin.ActualHeight}",
                            new WindowInteropHelper(floatWin).Handle);
                }).Task.ConfigureAwait(false);
                host.Log($"CapturePanel: capturing {winInfo}");
                if (hwnd == IntPtr.Zero) throw new InvalidOperationException("Floating window has no HWND yet.");

                // WGC captures DWM composition output, including D3DImage interop content like the
                // embedded scene preview's swap-chain.
                await GraphicsCaptureClient.CaptureToPngAsync(hwnd, path, WaitForWpfPresent).ConfigureAwait(false);
                host.Log($"CapturePanel: wrote → {path}");
                host.captures.Add((name, threshold));
            }
            catch (Exception ex)
            {
                host.CaptureFailed(name, ex);
            }
            finally
            {
                if (anchorable is not null && originalState is not null)
                {
                    try
                    {
                        await host.dispatcher.InvokeAsync(() => RestoreAnchorable(anchorable, originalState.Value)).Task.ConfigureAwait(false);
                    }
                    catch (Exception ex) { host.Log($"CapturePanel: restore failed: {ex}"); }
                }
            }
        }

        private async Task<bool> WaitForRevealedProperty(LayoutAnchorable anchorable, string memberName, double timeoutSeconds = 30)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                // The property grid can fill after the panel is shown
                var revealed = await host.dispatcher.InvokeAsync(() => RevealProperty(anchorable, memberName)).Task.ConfigureAwait(false);
                if (revealed)
                    return true;
                await Task.Delay(100).ConfigureAwait(false);
            }
            host.Log($"RevealProperty: '{memberName}' not found in '{anchorable.ContentId}' after {timeoutSeconds}s");
            return false;
        }

        /// <summary>
        /// Expands the property grid row of the member <paramref name="memberName"/> in the panel, and scrolls to it.
        /// </summary>
        private static bool RevealProperty(LayoutAnchorable anchorable, string memberName)
        {
            // A floating window hosts its panel in a child HWND, so the rows are not in the visual tree of the window
            var item = anchorable.Content is DependencyObject content ? FindPropertyItem(content, memberName) : null;
            if (item is null) return false;
            item.SetCurrentValue(ExpandableItemsControl.IsExpandedProperty, true);
            item.UpdateLayout();
            item.BringIntoView();
            item.UpdateLayout();
            return true;
        }

        private static PropertyViewItem? FindPropertyItem(DependencyObject node, string memberName)
        {
            if (node is PropertyViewItem { DataContext: NodeViewModel viewModel } item && viewModel.Name == memberName)
                return item;
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                if (FindPropertyItem(VisualTreeHelper.GetChild(node, i), memberName) is { } hit)
                    return hit;
            }
            return null;
        }

        /// <summary>
        /// Walks <see cref="Application.Windows"/> and returns the first top-level Window whose visual
        /// tree contains the LayoutAnchorable for <paramref name="contentId"/> — i.e. the floating
        /// window AvalonDock spawned by <c>Float()</c>. Skips the main GameStudioWindow.
        /// </summary>
        private static Window? FindFloatingWindow(string contentId)
        {
            var app = Application.Current;
            if (app is null) return null;
            foreach (var w in app.Windows.OfType<Window>())
            {
                if (w.GetType().Name == GameStudioWindowNames.GameStudio) continue;
                if (SearchTree(w, contentId, returnElement: false) is not null)
                    return w;
            }
            return null;
        }

        /// <summary>Finds the AvalonDock <see cref="LayoutAnchorable"/> with the matching <c>ContentId</c>.</summary>
        private static LayoutAnchorable? FindAnchorable(string contentId)
        {
            var app = Application.Current;
            if (app is null) return null;
            foreach (var w in app.Windows.OfType<Window>())
            {
                if (SearchTree(w, contentId, returnElement: false) is LayoutAnchorable hit) return hit;
            }
            return null;
        }

        private static object? SearchTree(DependencyObject node, string idOrTitle, bool returnElement)
        {
            // Anchorables (panels) match by ContentId; documents (asset editors) typically have
            // an empty ContentId and identify via Title (the asset URL). Asset URLs may carry a
            // /Namespace/ prefix, so a bare name also matches its last path segment.
            if (node is FrameworkElement fe && fe.DataContext is LayoutContent lc
                && (Matches(lc.ContentId) || Matches(lc.Title)))
                return returnElement ? fe : lc;

            bool Matches(string? candidate)
                => string.Equals(candidate, idOrTitle, StringComparison.Ordinal)
                   || (candidate is not null && candidate.EndsWith("/" + idOrTitle, StringComparison.Ordinal));
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                var hit = SearchTree(child, idOrTitle, returnElement);
                if (hit is not null) return hit;
            }
            return null;
        }

        private readonly record struct AnchorableState(bool WasAutoHidden, bool WasFloating, double OldFloatingWidth, double OldFloatingHeight);

        private static AnchorableState FloatAnchorable(LayoutAnchorable anchorable, int width, int height)
        {
            var state = new AnchorableState(anchorable.IsAutoHidden, anchorable.IsFloating, anchorable.FloatingWidth, anchorable.FloatingHeight);
            // Auto-hidden panels must be expanded before Float() can move them; otherwise the
            // anchorable stays parented to the auto-hide pane and Float() no-ops.
            if (state.WasAutoHidden) anchorable.ToggleAutoHide();
            anchorable.FloatingWidth = width;
            anchorable.FloatingHeight = height;
            if (!state.WasFloating) anchorable.Float();
            return state;
        }

        private static void RestoreAnchorable(LayoutAnchorable anchorable, AnchorableState state)
        {
            if (!state.WasFloating) anchorable.Dock();
            anchorable.FloatingWidth = state.OldFloatingWidth;
            anchorable.FloatingHeight = state.OldFloatingHeight;
            if (state.WasAutoHidden && !anchorable.IsAutoHidden) anchorable.ToggleAutoHide();
        }

        public Task<int> RunProject() =>
            host.dispatcher.InvokeAsync(async () =>
            {
                var debugging = TryGetDebugging();
                if (debugging is null) { host.Log("RunProject: GameStudioViewModel not found"); return -1; }
                host.Log("RunProject: invoking RunProjectAsync");
                var (ok, pid) = await debugging.RunProjectAsync().ConfigureAwait(true);
                if (!ok || pid is not { } processId) { host.Log("RunProject: failed"); return -1; }
                host.Log($"RunProject: launched pid={processId}");
                try
                {
                    lock (games)
                        games.Add(Process.GetProcessById(processId));
                }
                catch (ArgumentException) { /* already exited */ }
                return processId;
            }).Task.Unwrap();

        /// <summary>Kills the games that <see cref="RunProject"/> started and that still run, once the test has ended.</summary>
        /// <remarks>Game Studio leaves a game running when it exits, and the game keeps the output of the runner open.</remarks>
        public void StopGames()
        {
            lock (games)
            {
                foreach (var game in games)
                {
                    using (game)
                    {
                        if (game.HasExited)
                            continue;
                        host.Log($"StopGames: pid={game.Id} still runs after the test, killing");
                        try { game.Kill(entireProcessTree: true); } catch (Exception ex) { host.Log($"Kill failed: {ex.Message}"); }
                    }
                }
                games.Clear();
            }
        }

        public async Task<IntPtr> WaitForGameWindow(int pid, double timeoutSeconds = 60)
        {
            host.Log($"WaitForGameWindow: pid={pid} timeout={timeoutSeconds}s");
            Process proc;
            try { proc = Process.GetProcessById(pid); }
            catch (ArgumentException) { host.Log($"WaitForGameWindow: pid {pid} not found"); return IntPtr.Zero; }

            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (proc.HasExited) { host.Log($"WaitForGameWindow: pid {pid} exited"); return IntPtr.Zero; }
                proc.Refresh();
                var hwnd = proc.MainWindowHandle;
                if (hwnd != IntPtr.Zero)
                {
                    try { proc.WaitForInputIdle(2000); } catch { /* not a GUI app, or already idle */ }
                    host.Log($"WaitForGameWindow: hwnd=0x{hwnd.ToInt64():X}");
                    return hwnd;
                }
                await Task.Delay(200).ConfigureAwait(false);
            }
            host.Log($"WaitForGameWindow: timed out after {timeoutSeconds}s");
            return IntPtr.Zero;
        }

        public async Task WaitForGameFrames(IntPtr hwnd, int minFrames = 30, double postFirstFrameDelaySeconds = 2.0, double timeoutSeconds = 90)
        {
            host.Log($"WaitForGameFrames: hwnd=0x{hwnd.ToInt64():X} minFrames={minFrames} postFirstFrame={postFirstFrameDelaySeconds}s timeout={timeoutSeconds}s");
            await GraphicsCaptureClient.WaitForFramesAsync(hwnd, minFrames, postFirstFrameDelaySeconds, timeoutSeconds).ConfigureAwait(false);
        }

        public async Task ScreenshotHwnd(IntPtr hwnd, string name)
        {
            if (hwnd == IntPtr.Zero) { host.CaptureFailed(name, "window handle is zero"); return; }
            var path = Path.Combine(host.outputDir, ScreenshotsDir, name + ".png");
            try
            {
                await GraphicsCaptureClient.CaptureToPngAsync(hwnd, path).ConfigureAwait(false);
                host.captures.Add((name, null));
                host.Log($"ScreenshotHwnd: wrote → {path}");
            }
            catch (Exception ex) { host.CaptureFailed(name, ex); }
        }

        public async Task CloseGameWindow(int pid, double timeoutSeconds = 30)
        {
            host.Log($"CloseGameWindow: pid={pid} timeout={timeoutSeconds}s");
            Process proc;
            try { proc = Process.GetProcessById(pid); }
            catch (ArgumentException) { host.Log($"CloseGameWindow: pid {pid} not found"); return; }
            if (proc.HasExited) { host.Log($"CloseGameWindow: pid {pid} already exited"); return; }
            proc.Refresh();
            var hwnd = proc.MainWindowHandle;
            if (hwnd != IntPtr.Zero) PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            else host.Log("CloseGameWindow: no MainWindowHandle, will rely on Kill");
            if (!await Task.Run(() => proc.WaitForExit((int)(timeoutSeconds * 1000))).ConfigureAwait(false))
            {
                host.Log("CloseGameWindow: WM_CLOSE timed out, killing");
                try { proc.Kill(entireProcessTree: true); } catch (Exception ex) { host.Log($"Kill failed: {ex.Message}"); }
            }
            // Process.ExitCode requires a handle the runtime retained from Start; pids opened via
            // GetProcessById don't qualify. Just log exit.
            host.Log($"CloseGameWindow: pid={pid} exited");
        }

        private const int WM_CLOSE = 0x0010;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        [return: MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        private static DebuggingViewModel TryGetDebugging()
        {
            var app = Application.Current;
            if (app is null) return null;
            foreach (var w in app.Windows.OfType<Window>())
            {
                if (w.DataContext is GameStudioViewModel gs) return gs.Debugging;
            }
            return null;
        }

        public Task<Guid> AddAssetFromTemplate(Guid templateId, string templateName = null) =>
            host.dispatcher.InvokeAsync(async () =>
            {
                var session = TryGetSession();
                if (session is null) { host.Log("AddAssetFromTemplate: no session"); return Guid.Empty; }
                // Procedural-model variants all share the generator's TemplateId; Name disambiguates.
                var matches = session.FindTemplates(TemplateScope.Asset).Where(t => t.Id == templateId).ToList();
                var template = templateName is null
                    ? matches.FirstOrDefault()
                    : matches.FirstOrDefault(t => string.Equals(t.Name, templateName, StringComparison.Ordinal));
                if (template is null)
                {
                    host.Log($"AddAssetFromTemplate: template id={templateId} name='{templateName ?? "*"}' not found ({matches.Count} sharing Id: {string.Join(",", matches.Select(t => t.Name))})");
                    return Guid.Empty;
                }
                var assetView = session.AssetCollection;
                if (assetView is null) { host.Log("AddAssetFromTemplate: ActiveAssetView is null"); return Guid.Empty; }
                if (!SelectAssetCreationFolder(session, "AddAssetFromTemplate")) return Guid.Empty;
                var templateVm = new TemplateDescriptionViewModel(session.ServiceProvider, template);
                var created = await assetView.RunAssetTemplateAsync(templateVm, null).ConfigureAwait(true);
                if (created is null || created.Count == 0) { host.Log("AddAssetFromTemplate: RunAssetTemplate returned no asset"); return Guid.Empty; }
                host.Log($"AddAssetFromTemplate: created '{created[0].Url}' (id={created[0].Id})");
                return (Guid)created[0].Id;
            }).Task.Unwrap();

        // RunAssetTemplate's target-folder lookup uses SelectedLocations and pops a modal
        // MessageBox if nothing is selected (or if the selected package isn't editable —
        // the case for per-platform exec projects, whose package surfaces as read-only).
        // Force-select the first editable package's asset root so creation proceeds
        // without UI prompts. Note SelectedLocations stores objects (UI binding), so
        // clearing + re-adding rather than swapping.
        private bool SelectAssetCreationFolder(SessionViewModel session, string caller)
        {
            var editablePackage = session.LocalPackages.FirstOrDefault(p => p.IsEditable);
            if (editablePackage is null) { host.Log($"{caller}: no editable LocalPackages to default-select"); return false; }
            var rootDir = editablePackage.AssetMountPoint;
            session.AssetCollection.SelectedLocations.Clear();
            session.AssetCollection.SelectedLocations.Add(rootDir);
            host.Log($"{caller}: default-selected '{rootDir.Path}' in package '{editablePackage.Name}' as creation target");
            return true;
        }

        public Task<Guid> ImportModelFile(string path) =>
            host.dispatcher.InvokeAsync(async () =>
            {
                var session = TryGetSession();
                if (session is null) { host.Log("ImportModelFile: no session"); return Guid.Empty; }
                if (!File.Exists(path)) { host.Log($"ImportModelFile: '{path}' not found"); return Guid.Empty; }
                var template = session.FindTemplates(TemplateScope.Asset).FirstOrDefault(t => t.Id == ModelFromFileTemplateGenerator.Id);
                if (template is null) { host.Log("ImportModelFile: model template not found"); return Guid.Empty; }
                if (!SelectAssetCreationFolder(session, "ImportModelFile")) return Guid.Empty;
                // A file outside the resource folders makes the editor ask, in two message boxes, whether and where to copy it.
                // Copy it first, to where the default answers put it.
                var resources = session.LocalPackages.First(p => p.IsEditable).Package.ResourceFolders.FirstOrDefault();
                if (resources is null) { host.Log("ImportModelFile: the package has no resource folder"); return Guid.Empty; }
                var source = UPath.Combine(resources, new UFile(Path.GetFileName(path)));
                Directory.CreateDirectory(resources.ToOSPath());
                File.Copy(path, source.ToOSPath(), overwrite: true);
                host.Log($"ImportModelFile: importing '{source}'");

                var templateVm = new TemplateDescriptionViewModel(session.ServiceProvider, template);
                var created = await session.AssetCollection.RunAssetTemplateAsync(templateVm, [source]).ConfigureAwait(true);

                // The progress window stays open after warnings, and would be the window that a screenshot captures
                foreach (var progress in Application.Current.Windows.OfType<Window>().Where(w => w.GetType().Name == "WorkProgressWindow").ToList())
                {
                    host.Log("ImportModelFile: closing the progress window");
                    progress.Close();
                }

                var model = created?.FirstOrDefault(a => a.Asset is ModelAsset);
                if (model is null) { host.Log($"ImportModelFile: no Model asset created from '{path}'"); return Guid.Empty; }
                host.Log($"ImportModelFile: created '{model.Url}' (id={model.Id}) with {created!.Count} asset(s)");
                return (Guid)model.Id;
            }).Task.Unwrap();

        public async Task<bool> SetAssetMember(Guid assetId, string memberName, object value, double timeoutSeconds = 60)
        {
            var updated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnMessage(ILogMessage message)
            {
                if (message.Module != "Preview") return;
                if (message.Text.StartsWith("Preview updated", StringComparison.Ordinal))
                    updated.TrySetResult(true);
                else if (message.Text.StartsWith("Unable to update the preview", StringComparison.Ordinal))
                    updated.TrySetResult(false);
            }

            GlobalLogger.GlobalMessageLogged += OnMessage;
            try
            {
                var changed = await host.dispatcher.InvokeAsync(() => ChangeAssetMember(assetId, memberName, value)).Task.ConfigureAwait(false);
                if (changed is null) return false;
                if (changed == false) return true;

                if (await Task.WhenAny(updated.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))).ConfigureAwait(false) != updated.Task)
                {
                    host.Log($"SetAssetMember: the preview did not update within {timeoutSeconds}s after setting '{memberName}'");
                    return false;
                }
                await WaitIdle();
                return updated.Task.Result;
            }
            finally
            {
                GlobalLogger.GlobalMessageLogged -= OnMessage;
            }
        }

        /// <summary>Returns true if the member changed, false if it already had the value, null on failure.</summary>
        private bool? ChangeAssetMember(Guid assetId, string memberName, object value)
        {
            var session = TryGetSession();
            var asset = session?.AllAssets.FirstOrDefault(a => (Guid)a.Id == assetId);
            if (session is null || asset?.PropertyGraph is null) { host.Log($"SetAssetMember: asset id={assetId} not found"); return null; }
            var member = asset.PropertyGraph.RootNode.TryGetChild(memberName);
            if (member is null) { host.Log($"SetAssetMember: '{asset.Url}' has no member '{memberName}'"); return null; }

            var screenSizes = value as IReadOnlyList<float>;
            var current = member.Retrieve()!;
            var same = screenSizes is null ? Equals(current, value) : ((IEnumerable<ModelLod>)current).Select(x => x.ScreenSize).SequenceEqual(screenSizes);
            var text = screenSizes is null ? $"{value}" : $"[{string.Join(", ", screenSizes)}]";
            if (same) { host.Log($"SetAssetMember: '{memberName}' is already {text}"); return false; }

            var actions = session.ServiceProvider.Get<IUndoRedoService>();
            using (var transaction = actions.CreateTransaction())
            {
                if (screenSizes is null)
                {
                    member.Update(value);
                }
                else
                {
                    var list = member.Target!;
                    for (var i = ((ICollection<ModelLod>)current).Count - 1; i >= 0; i--)
                    {
                        var index = new NodeIndex(i);
                        list.Remove(list.Retrieve(index), index);
                    }
                    foreach (var screenSize in screenSizes)
                    {
                        var lod = new ModelLod { ScreenSize = screenSize };
                        list.Add(lod);
                    }
                }
                actions.SetName(transaction, $"Set {memberName}");
            }
            host.Log($"SetAssetMember: '{asset.Url}' {memberName} = {text}");
            return true;
        }

        public Task<bool> SetLodModelLevels(Guid lodModelId, IReadOnlyList<(Guid ModelId, float ScreenSize)> levels) =>
            host.dispatcher.InvokeAsync(() =>
            {
                var session = TryGetSession();
                var asset = session?.AllAssets.FirstOrDefault(a => (Guid)a.Id == lodModelId);
                if (session is null || asset?.PropertyGraph is null || asset.Asset is not LodModelAsset lodModel) { host.Log($"SetLodModelLevels: LOD model id={lodModelId} not found"); return false; }

                var entries = new List<LodModelLevel>();
                foreach (var (modelId, screenSize) in levels)
                {
                    var model = session.AllAssets.FirstOrDefault(a => (Guid)a.Id == modelId);
                    if (model is null) { host.Log($"SetLodModelLevels: model asset id={modelId} not found"); return false; }
                    var reference = ContentReferenceHelper.CreateReference<Model>(model);
                    entries.Add(new LodModelLevel { Model = reference, ScreenSize = screenSize });
                }

                var actions = session.ServiceProvider.Get<IUndoRedoService>();
                using (var transaction = actions.CreateTransaction())
                {
                    var list = asset.PropertyGraph.RootNode[nameof(LodModelAsset.Levels)].Target!;
                    for (var i = lodModel.Levels.Count - 1; i >= 0; i--)
                    {
                        var index = new NodeIndex(i);
                        list.Remove(list.Retrieve(index), index);
                    }
                    foreach (var entry in entries)
                    {
                        list.Add(entry);
                    }
                    actions.SetName(transaction, $"Set {nameof(LodModelAsset.Levels)}");
                }
                host.Log($"SetLodModelLevels: '{asset.Url}' has {entries.Count} levels");
                return true;
            }).Task;

        /// <summary>The view model of the Model preview shown in the preview panel, if any. UI thread only.</summary>
        private static ModelPreviewViewModel? TryGetModelPreview()
        {
            var gameStudio = Application.Current?.Windows.OfType<Window>().Select(w => w.DataContext).OfType<GameStudioViewModel>().FirstOrDefault();
            return (gameStudio?.Preview.PreviewObject as FrameworkElement)?.DataContext as ModelPreviewViewModel;
        }

        public async Task<bool> SetPreviewLevelOption(int option, double timeoutSeconds = 30)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                // The preview fills the choices once it has drawn the model
                var set = await host.dispatcher.InvokeAsync(() =>
                {
                    var preview = TryGetModelPreview();
                    if (preview is null || option >= preview.LevelOptions.Count) return false;
                    preview.SelectedLevelOption = option;
                    return true;
                }).Task.ConfigureAwait(false);
                if (set)
                {
                    host.Log($"SetPreviewLevelOption: {option}");
                    return true;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
            host.Log($"SetPreviewLevelOption: option {option} not available after {timeoutSeconds}s");
            return false;
        }

        public async Task<bool> WaitForPreviewDrawnLevel(string drawnLevelText, double timeoutSeconds = 60)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            var state = "no Model preview";
            while (DateTime.UtcNow < deadline)
            {
                var (drawn, description) = await host.dispatcher.InvokeAsync(() =>
                {
                    var preview = TryGetModelPreview();
                    return preview is null
                        ? (null, "no Model preview")
                        : (preview.DrawnLevelText, $"drawn '{preview.DrawnLevelText}', Screen size {preview.ScreenSizeText}, hint '{preview.Hint}'");
                }).Task.ConfigureAwait(false);
                state = description;
                if (drawn == drawnLevelText)
                {
                    host.Log($"WaitForPreviewDrawnLevel: {state}");
                    return true;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
            host.Log($"WaitForPreviewDrawnLevel: expected '{drawnLevelText}' within {timeoutSeconds}s, got {state}");
            return false;
        }

        public Task<string?> OpenAssetEditor(string assetUrl) =>
            host.dispatcher.InvokeAsync(async () =>
            {
                var session = TryGetSession();
                if (session is null) { host.Log("OpenAssetEditor: no session"); return (string?)null; }
                // Exact Url first, then a trailing-segment match so callers can pass just the script name.
                var asset = session.AllAssets.FirstOrDefault(a => string.Equals(a.Url, assetUrl, StringComparison.OrdinalIgnoreCase))
                         ?? session.AllAssets.FirstOrDefault(a => a.Url.EndsWith(assetUrl, StringComparison.OrdinalIgnoreCase));
                if (asset is null)
                {
                    host.Log($"OpenAssetEditor: '{assetUrl}' not found among {session.AllAssets.Count()} assets");
                    return (string?)null;
                }
                if (session.ServiceProvider.TryGet<IAssetEditorsManager>() is not { } aem) { host.Log("OpenAssetEditor: no IAssetEditorsManager"); return (string?)null; }
                await aem.OpenAssetEditorAsync(asset).ConfigureAwait(true);
                host.Log($"OpenAssetEditor: opened '{asset.Url}' (id={asset.Id})");
                return asset.Url;
            }).Task.Unwrap();

        public async Task<bool> WaitForSyntaxHighlighting(string title, double timeoutSeconds = 60)
        {
            host.Log($"WaitForSyntaxHighlighting: '{title}' (timeout={timeoutSeconds}s)");
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            var colors = 0;
            while (DateTime.UtcNow < deadline)
            {
                colors = await host.dispatcher.InvokeAsync(() => CountEditorTextColors(title)).Task.ConfigureAwait(false);
                if (colors >= 3)
                {
                    host.Log($"WaitForSyntaxHighlighting: '{title}' shows {colors} text colors");
                    return true;
                }
                await Task.Delay(250).ConfigureAwait(false);
            }
            host.Log($"WaitForSyntaxHighlighting: '{title}' timed out with {colors} text color(s)");
            return false;
        }

        /// <summary>
        /// Counts distinct foreground colors across the visible lines of the AvalonEdit text view
        /// hosted by the document pane titled <paramref name="title"/>. One color = plain
        /// (unclassified) text; several = Roslyn classification applied. 0 = pane/view not found
        /// or not rendered yet.
        /// </summary>
        private static int CountEditorTextColors(string title)
        {
            if (FindAnchorable(title)?.Content is not DependencyObject content) return 0;
            var textView = FindVisualDescendant<ICSharpCode.AvalonEdit.Rendering.TextView>(content);
            if (textView is null || !textView.VisualLinesValid) return 0;
            var colors = new HashSet<System.Windows.Media.Color>();
            foreach (var line in textView.VisualLines)
            {
                foreach (var element in line.Elements)
                {
                    if (element.TextRunProperties?.ForegroundBrush is SolidColorBrush brush)
                        colors.Add(brush.Color);
                }
            }
            return colors.Count;
        }

        private static T? FindVisualDescendant<T>(DependencyObject node) where T : DependencyObject
        {
            if (node is T hit) return hit;
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                if (FindVisualDescendant<T>(VisualTreeHelper.GetChild(node, i)) is { } childHit)
                    return childHit;
            }
            return null;
        }

        public async Task QueueAssetPickerResponse(string assetName, double timeoutSeconds = 30)
        {
            host.Log($"QueueAssetPickerResponse: assetName='{assetName ?? "<cancel>"}' timeout={timeoutSeconds}s");
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            // Poll for the AssetPickerWindow to appear, then resolve it on the dispatcher.
            while (DateTime.UtcNow < deadline)
            {
                var resolved = await host.dispatcher.InvokeAsync(() => TryResolveAssetPicker(assetName)).Task.ConfigureAwait(false);
                if (resolved) return;
                await Task.Delay(150).ConfigureAwait(false);
            }
            host.Log($"QueueAssetPickerResponse: timed out — no AssetPickerWindow appeared within {timeoutSeconds}s");
        }

        private bool TryResolveAssetPicker(string assetName)
        {
            var picker = Application.Current?.Windows.OfType<AssetPickerWindow>().FirstOrDefault(w => w.IsLoaded && w.IsVisible);
            if (picker is null) return false;
            if (assetName is null)
            {
                picker.RequestClose(DialogResult.Cancel);
                host.Log("QueueAssetPickerResponse: cancelled picker");
                return true;
            }
            var asset = picker.Session.AllAssets.FirstOrDefault(a => string.Equals(a.Name, assetName, StringComparison.Ordinal));
            if (asset is null)
            {
                host.Log($"QueueAssetPickerResponse: asset '{assetName}' not found; cancelling");
                picker.RequestClose(DialogResult.Cancel);
                return true;
            }
            picker.AssetView.SelectAssets(new[] { asset });
            picker.RequestClose(DialogResult.Ok);
            host.Log($"QueueAssetPickerResponse: selected '{asset.Url}' (id={asset.Id}) and confirmed");
            return true;
        }

        public Task<bool> AddEntityToScene(string entityName, Guid modelAssetId, Vector3 position) =>
            host.dispatcher.InvokeAsync(() =>
            {
                var session = TryGetSession();
                if (session is null) { host.Log("AddEntityToScene: no session"); return false; }
                var modelAsset = session.AllAssets.FirstOrDefault(a => (Guid)a.Id == modelAssetId);
                if (modelAsset is null) { host.Log($"AddEntityToScene: model asset id={modelAssetId} not found"); return false; }
                var sceneEditor = TryGetOpenSceneEditor();
                if (sceneEditor is null) { host.Log("AddEntityToScene: no SceneEditorViewModel open"); return false; }
                var factory = new ModelEntityFactory(entityName, modelAsset.Id, modelAsset.Url, position);
                sceneEditor.CreateEntityInRootCommand.Execute(factory);
                host.Log($"AddEntityToScene: '{entityName}' factory dispatched (modelAsset='{modelAsset.Url}', position={position})");
                return true;
            }).Task;

        public async Task<bool> WaitForPreview(Guid assetId, double timeoutSeconds = 60)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            string? previewed = null;
            while (DateTime.UtcNow < deadline)
            {
                var asset = await host.dispatcher.InvokeAsync(() => TryGetSession()?.ServiceProvider.TryGet<GameStudioPreviewService>()?.PreviewedAsset).Task.ConfigureAwait(false);
                if (asset is not null && (Guid)asset.Id == assetId)
                {
                    host.Log($"WaitForPreview: preview of '{asset.Url}' shown");
                    return true;
                }
                previewed = asset?.Url;
                await Task.Delay(100).ConfigureAwait(false);
            }
            host.Log($"WaitForPreview: timed out after {timeoutSeconds}s waiting for the preview of id={assetId} (shown: {previewed ?? "none"})");
            return false;
        }

        public async Task<bool> WaitForPreviewBuilding(Guid assetId, double timeoutSeconds = 60)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            var service = await host.dispatcher.InvokeAsync(() => TryGetSession()?.ServiceProvider.TryGet<GameStudioPreviewService>()).Task.ConfigureAwait(false);
            if (service is null) { host.Log("WaitForPreviewBuilding: no preview service"); return false; }
            while (DateTime.UtcNow < deadline)
            {
                // Read off the UI thread, every 10 ms: a build can take less than a second
                if (service.PreviewBuildingAsset is { } building && (Guid)building.Id == assetId)
                {
                    host.Log($"WaitForPreviewBuilding: preview of '{building.Url}' building");
                    return true;
                }
                if (service.PreviewedAsset is { } previewed && (Guid)previewed.Id == assetId)
                {
                    host.Log($"WaitForPreviewBuilding: preview of '{previewed.Url}' already shown, its build was not seen");
                    return true;
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
            host.Log($"WaitForPreviewBuilding: timed out after {timeoutSeconds}s waiting for the preview of id={assetId} to build");
            return false;
        }

        public Task<Guid> SelectAsset(string assetName) =>
            host.dispatcher.InvokeAsync(() =>
            {
                var session = TryGetSession();
                if (session is null) { host.Log("SelectAsset: no session"); return Guid.Empty; }
                var asset = session.AllAssets.FirstOrDefault(a => string.Equals(a.Name, assetName, StringComparison.Ordinal));
                if (asset is null) { host.Log($"SelectAsset: '{assetName}' not found"); return Guid.Empty; }
                session.AssetCollection.SelectAssets([asset]);
                host.Log($"SelectAsset: selected '{asset.Url}' (id={asset.Id})");
                return (Guid)asset.Id;
            }).Task;

        private static SceneEditorViewModel TryGetOpenSceneEditor()
        {
            var session = TryGetSession();
            if (session?.ServiceProvider.TryGet<IAssetEditorsManager>() is not AssetEditorsManager aem) return null;
            return aem.EditorViewModels.OfType<SceneEditorViewModel>().FirstOrDefault();
        }

        /// <summary>
        /// Entity with <c>ModelComponent</c> + transform pre-set. <c>CreateEntityInRootCommand</c>
        /// preserves the factory-set position (its mouse-position branch is skipped).
        /// </summary>
        private sealed class ModelEntityFactory : IEntityFactory
        {
            private readonly string entityName;
            private readonly Stride.Core.Assets.AssetId modelId;
            private readonly string modelUrl;
            private readonly Vector3 position;

            public ModelEntityFactory(string entityName, Stride.Core.Assets.AssetId modelId, string modelUrl, Vector3 position)
            {
                this.entityName = entityName;
                this.modelId = modelId;
                this.modelUrl = modelUrl;
                this.position = position;
            }

            public Task<Entity> CreateEntity(IEntityHierarchyItemViewModel parent)
            {
                var entity = new Entity(entityName);
                entity.Transform.Position = position;
                var modelRef = AttachedReferenceManager.CreateProxyObject<Model>(modelId, modelUrl);
                entity.Add(new ModelComponent { Model = modelRef });
                return Task.FromResult(entity);
            }
        }

        public Task<int> CountUnloadable() =>
            host.dispatcher.InvokeAsync(() =>
            {
                var session = TryGetSession();
                if (session is null) { host.Log("CountUnloadable: no session"); return 0; }
                var found = new List<string>();
                foreach (var asset in session.AllAssets)
                    foreach (var u in UnloadableObjectRemover.Discover(asset.Asset))
                        found.Add($"  {asset.Url}: {u.MemberPath}");
                if (found.Count > 0)
                    host.Log($"CountUnloadable: {found.Count} unloadable object(s):\n{string.Join("\n", found)}");
                else
                    host.Log("CountUnloadable: none");
                return found.Count;
            }).Task;

        public async Task<IReadOnlyList<string>> GetAssetLogMessages()
        {
            // The panel refreshes its messages 500 ms after a change
            await Task.Delay(TimeSpan.FromSeconds(1));
            return await host.dispatcher.InvokeAsync(() =>
            {
                var session = TryGetSession();
                if (session is null) { host.Log("GetAssetLogMessages: no session"); return (IReadOnlyList<string>)[]; }
                var messages = session.AssetLog.FilteredMessages
                    .Where(x => x.IsAtLeast(LogMessageType.Warning))
                    .Select(x => $"  {x.Type} [{AssetLogViewModel.GetAssetUrl(x)}] {x.Module}: {x.Text}")
                    .ToList();
                host.Log($"GetAssetLogMessages: {messages.Count} message(s){(messages.Count > 0 ? ":\n" + string.Join("\n", messages) : "")}");
                return (IReadOnlyList<string>)messages;
            }).Task;
        }

        // RunTest shuts down once the test returns, after writing done.json
        public void Exit(int newExitCode = 0) => host.ExitCode = newExitCode;

        public void ShutdownInternal()
        {
            host.dispatcher.BeginInvoke(async () =>
            {
                Environment.ExitCode = host.ExitCode;
                var app = Application.Current;
                if (app is null) return;
                foreach (var win in app.Windows.Cast<Window>().ToList())
                {
                    try
                    {
                        // Game Studio finishes its close asynchronously; give it time before Shutdown cuts it short
                        if (win is Stride.Core.Presentation.Windows.IAsyncClosableWindow closable)
                            await Task.WhenAny(closable.TryClose(), Task.Delay(TimeSpan.FromSeconds(30)));
                        else
                            win.Close();
                    }
                    catch { /* best-effort */ }
                }
                app.Shutdown(host.ExitCode);
            });
        }

        private static Window? ResolveCaptureWindow()
        {
            var app = Application.Current;
            if (app is null) return null;
            return app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                ?? app.Windows.OfType<Window>().LastOrDefault(w => w.IsLoaded)
                ?? app.MainWindow;
        }
    }
}
