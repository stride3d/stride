// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;
using Stride.Assets.Editor.ViewModels;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Editor.ViewModels.Progress;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Avalonia.Controls;
using Stride.Core.Presentation.Quantum.ViewModels;
using Stride.Editor.Build;
using Stride.Editor.Preview;
using Stride.GameStudio.Avalonia.ViewModels;
using Stride.GameStudio.Avalonia.Views;
using Stride.Tests;

namespace Stride.Editor.Avalonia.ScreenshotTests;

/// <summary>
/// Drives the Game Studio of this process for a scenario: waits, clicks and pictures.
/// </summary>
internal sealed class EditorDriver(string screenshotDirectory, bool isHeadless)
{
    private readonly Stopwatch clock = Stopwatch.StartNew();

    private static IClassicDesktopStyleApplicationLifetime Lifetime => (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;

    /// <summary>
    /// Runs a scenario, closes Game Studio and ends the process: with 1 when something failed, and a picture of each open window.
    /// </summary>
    public async Task RunAsync(Func<EditorDriver, Task> scenario)
    {
        var exitCode = 0;
        try
        {
            await scenario(this);
            Log("closing Game Studio");
            foreach (var dialog in Lifetime.Windows.Where(x => x != Lifetime.MainWindow).ToList())
                dialog.Close();
            Lifetime.MainWindow?.Close();
            await WaitForAsync("Game Studio to close", () => Lifetime.Windows.Count == 0, 60);
        }
        catch (Exception e)
        {
            exitCode = 1;
            Log($"FAILED: {e}");
            var editor = (Lifetime.MainWindow?.DataContext as MainViewModel)?.Session?.EditorCollection.ActiveEditor;
            if (editor is EntityHierarchyEditorViewModel { Controller.Logger: LoggerResult { Messages: var messages } })
            {
                // By index: the game may add messages meanwhile
                for (var i = 0; i < messages.Count; i++)
                {
                    if (messages[i].Type >= LogMessageType.Info)
                        Log($"[{messages[i].Type}] Scene: {messages[i].Text}");
                }
            }
            foreach (var window in Lifetime.Windows.ToList())
            {
                using var picture = await DrawAsync(window);
                picture.Save(Path.Combine(screenshotDirectory, "..", $"failed-{window.GetType().Name}.png"));
            }
        }
        Lifetime.Shutdown(exitCode);
    }

    /// <summary>
    /// Waits for a condition. Fails at once when the progress window of an operation stays open: it shows errors to the user.
    /// </summary>
    public async Task WaitForAsync(string what, Func<bool> condition, int timeoutSeconds = 180)
    {
        var start = clock.Elapsed;
        while (!condition())
        {
            foreach (var window in Lifetime.Windows.OfType<ProgressWindow>())
            {
                if (window.DataContext is WorkProgressViewModel { WorkDone: true } work && work.ShouldStayOpen())
                    throw new InvalidOperationException($"'{work.Title}' failed: {string.Join(Environment.NewLine, work.Log.Messages.Where(x => x.Type >= LogMessageType.Warning).Select(x => x.Text))}");
            }
            if (clock.Elapsed - start > TimeSpan.FromSeconds(timeoutSeconds))
                throw new TimeoutException($"Waited {timeoutSeconds} s for {what}. Open windows: {string.Join(", ", Lifetime.Windows.Select(x => $"{x.GetType().Name} '{x.Title}'"))}");
            await Task.Delay(50);
        }
        Log($"{what}: after {(clock.Elapsed - start).TotalSeconds:F1} s");
    }

    public async Task<T> WaitForWindowAsync<T>(Func<T, bool>? condition = null) where T : Window
    {
        T? window = null;
        await WaitForAsync(typeof(T).Name, () => (window = Lifetime.Windows.OfType<T>().FirstOrDefault(x => x.IsVisible && condition?.Invoke(x) != false)) is not null);
        return window!;
    }

    public async Task ClickAsync(Window window, string buttonName)
    {
        var button = window.FindControl<Button>(buttonName)!;
        await WaitForAsync($"{buttonName} to be enabled", () => button.IsEffectivelyEnabled && button.Bounds.Width > 0, 30);
        ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(button)).Invoke();
    }

    /// <summary>
    /// Waits until the assets, the shaders and the thumbnails have been built and the scene shows them, for some time and some frames.
    /// </summary>
    public async Task WaitForIdleAsync(MainWindow window)
    {
        var session = ((MainViewModel)window.DataContext!).Session!;
        var services = session.ServiceProvider;
        var scene = session.EditorCollection.ActiveEditor as EntityHierarchyEditorViewModel;
        var busy = clock.Elapsed;
        var frames = 0;
        var frame = Task.CompletedTask;
        await WaitForAsync("the builds and the scene", () =>
        {
            // The game answers between two frames. The time alone is not enough: a frame that creates many pipelines can take seconds.
            if (scene?.Controller is { } game && frame.IsCompleted)
            {
                frames++;
                frame = game.InvokeAsync(() => { });
            }
            // Work comes in steps: a queue is empty for a moment before the next one fills
            if (services.TryGet<AssetBuilderService>() is not { QueuedBuildUnitCount: 0 }
                || services.TryGet<GameStudioBuilderService>() is not { PendingShaderCompilationCount: 0 }
                || services.TryGet<IThumbnailService>() is not { PendingThumbnailCount: 0 }
                || scene is { ViewOptions: null } or { CompilingAssets: true })
            {
                busy = clock.Elapsed;
                frames = 0;
            }
            return clock.Elapsed - busy > TimeSpan.FromSeconds(3) && (scene is null || frames >= 20);
        }, 300);
    }

    /// <summary>
    /// Waits until the preview shows an asset, for some frames.
    /// </summary>
    public async Task WaitForPreviewAsync(SessionViewModel session, AssetViewModel asset)
    {
        var preview = (GameStudioPreviewServiceBase)session.ServiceProvider.Get<IAssetPreviewService>();
        await WaitForAsync($"the preview of {asset.Name}", () => preview.PreviewedAsset == asset);
        var frame = preview.PreviewGame.DrawTime.FrameCount;
        await WaitForAsync("the frames of the preview", () => preview.PreviewGame.DrawTime.FrameCount >= frame + 20);
    }

    /// <summary>
    /// Waits until the preview of an asset builds, or shows already when its build was too short to be seen.
    /// </summary>
    public Task WaitForPreviewBuildAsync(SessionViewModel session, AssetViewModel asset)
    {
        var preview = (GameStudioPreviewServiceBase)session.ServiceProvider.Get<IAssetPreviewService>();
        return WaitForAsync($"the preview of {asset.Name} to build", () => preview.PreviewBuildingAsset == asset || preview.PreviewedAsset == asset);
    }

    /// <summary>
    /// Drags data over a control and drops it there.
    /// </summary>
    /// <param name="position">The position in the control, from (0, 0) to (1, 1).</param>
    public static void Drop(Window window, Control target, Point position, IDataTransfer data)
    {
        var point = target.TranslatePoint(new Point(position.X * target.Bounds.Width, position.Y * target.Bounds.Height), window)!.Value;
        foreach (var type in (RawDragEventType[])[RawDragEventType.DragEnter, RawDragEventType.DragOver, RawDragEventType.Drop])
            window.DragDrop(point, type, data, DragDropEffects.Copy | DragDropEffects.Move);
    }

    /// <summary>
    /// Fails when the session has an object that could not be loaded, or a warning or an error in its "Asset errors" panel.
    /// </summary>
    public static async Task CheckAssetsAsync(MainWindow window)
    {
        // The panel shows its messages 500 ms after a change
        await Task.Delay(1000);
        var session = ((MainViewModel)window.DataContext!).Session!;
        var problems = session.AllAssets
            .SelectMany(asset => UnloadableObjectRemover.Discover(asset.Asset).Select(x => $"{asset.Url}: {x.MemberPath} could not be loaded"))
            .ToList();
        if (problems.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        CheckLog(session.AssetLog.FilteredMessages);
    }

    /// <summary>
    /// Fails when a log has a warning or an error.
    /// </summary>
    public static void CheckLog(IEnumerable<ILogMessage> messages)
    {
        var problems = messages.Where(x => x.IsAtLeast(LogMessageType.Warning)).Select(x => $"{x.Type}: {x.Text}").ToList();
        if (problems.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// Fails when the property grid shows another text for a property: a picture with one other digit still matches its baseline.
    /// </summary>
    /// <param name="expected">The names of the properties, and the texts of their boxes, separated by spaces.</param>
    public static void CheckProperties(PropertyGridView grid, params (string Name, string Text)[] expected)
    {
        var texts = grid.GetVisualDescendants().OfType<TextBox>().Where(x => x.IsEffectivelyVisible)
            .ToLookup(x => (x.FindAncestorOfType<PropertyViewItem>()?.DataContext as NodeViewModel)?.DisplayName, x => x.Text);
        var problems = expected.Select(x => (x.Name, x.Text, Shown: string.Join(' ', texts[x.Name]))).Where(x => x.Shown != x.Text)
            .Select(x => $"The property grid shows '{x.Shown}' for {x.Name} instead of '{x.Text}'").ToList();
        if (problems.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// Adds a picture that something else took, under its file name.
    /// </summary>
    public void AddPicture(string path) => File.Copy(path, Path.Combine(screenshotDirectory, Path.GetFileName(path)));

    /// <summary>
    /// Saves a picture of a window, or of one control of it, once two pictures in a row are the same.
    /// </summary>
    /// <param name="name">The name of the picture, and of its baseline.</param>
    /// <param name="hidden">The controls whose content depends on the machine, painted over.</param>
    public async Task CaptureAsync(Control control, string name, params Control[] hidden)
    {
        var window = (Window)TopLevel.GetTopLevel(control)!;
        // No blinking caret
        window.FocusManager?.Focus(null);
        var path = Path.Combine(screenshotDirectory, name + ".png");
        var start = clock.Elapsed;
        Picture? last = null;
        while (true)
        {
            using (var frame = await DrawAsync(window))
            {
                var area = AreaOf(control).Intersect(new PixelRect(frame.PixelSize));
                using var cropped = Crop(frame, area);
                foreach (var other in hidden)
                    PaintOver(cropped, AreaOf(other).Translate(new PixelVector(-area.X, -area.Y)));
                cropped.Save(path);
            }
            var picture = Picture.Load(path);
            if (last is not null && picture.CompareTo(last).IsMatch)
                break;
            if (clock.Elapsed - start > TimeSpan.FromSeconds(60))
                throw new TimeoutException($"{name} still changes after 60 s: {picture.CompareTo(last!)}");
            last = picture;
            await Task.Delay(500);
        }
        Log($"picture {name}");

        PixelRect AreaOf(Control x) => PixelRect.FromRect(new Rect(x.TranslatePoint(default, window)!.Value, x.Bounds.Size), 1);
    }

    /// <summary>
    /// Gets what a window shows. For a real window, the compositor draws it on the GPU, with the scene that the game shares with it.
    /// </summary>
    private async Task<WriteableBitmap> DrawAsync(Window window)
    {
        if (isHeadless)
            return window.CaptureRenderedFrame() ?? throw new InvalidOperationException($"{window.GetType().Name} drew nothing.");
        var visual = ElementComposition.GetElementVisual(window)!;
        using var snapshot = await visual.Compositor.CreateCompositionVisualSnapshot(visual, 1);
        // A snapshot can be saved, but does not give its pixels
        using var stream = new MemoryStream();
        snapshot.Save(stream);
        stream.Position = 0;
        return WriteableBitmap.Decode(stream);
    }

    private static WriteableBitmap Crop(WriteableBitmap frame, PixelRect area)
    {
        var result = new WriteableBitmap(area.Size, frame.Dpi, frame.Format, frame.AlphaFormat);
        using var buffer = result.Lock();
        frame.CopyPixels(area, buffer.Address, buffer.RowBytes * area.Height, buffer.RowBytes);
        return result;
    }

    private static unsafe void PaintOver(WriteableBitmap picture, PixelRect area)
    {
        using var buffer = picture.Lock();
        var pixels = area.Intersect(new PixelRect(buffer.Size));
        for (var y = pixels.Y; y < pixels.Bottom; y++)
            new Span<uint>((void*)(buffer.Address + y * buffer.RowBytes + pixels.X * sizeof(uint)), pixels.Width).Fill(0xFF808080);
    }

    private void Log(string message) => Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:F1}s {message}");
}
