using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Stride.Assets.Entities;
using Stride.Assets.Presentation.ViewModel;
using Stride.Core.Mathematics;
using Stride.Core.Quantum;
using Stride.Engine;
using Stride.GameStudio.AutoTesting;
using Stride.GameStudio.View;
using Stride.GameStudio.ViewModels;

namespace Stride.Editor.Tests;

[UITest]
public sealed class SceneSyncPreview : IUITest
{
    public async Task Run(IUITestContext ctx)
    {
        if (!await ctx.WaitForWindow(nameof(GameStudioWindow), 90))
            throw new InvalidOperationException("The project editor did not open.");
        if (await ctx.OpenAssetEditor("MainScene") is null)
            throw new InvalidOperationException("The generated project's MainScene was missing.");

        var dispatcher = Application.Current.Dispatcher;
        var studio = GameStudioViewModel.GameStudio;
        var session = studio.Session;
        Guid[] History() => session.UndoRedoService.RetrieveAllTransactions().Select(t => t.Id).ToArray();
        var (scene, position, original, draft, before) = await dispatcher.InvokeAsync(() =>
        {
            var window = Application.Current.Windows.OfType<GameStudioWindow>().Single();
            var toggle = Descendants(window).OfType<ToggleButton>().Single(x => x.Content as string == "Scene Sync");
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            if (!studio.Debugging.SceneSyncEnabled) throw new Exception("Scene Sync toolbar binding failed.");
            var scene = session.AllAssets.OfType<SceneViewModel>().Single(x => x.Url.EndsWith("MainScene"));
            var asset = (SceneAsset)scene.AssetItem.Asset;
            var camera = asset.Hierarchy.Parts.Values.Select(x => x.Entity).Single(x => x.Name == "Camera");
            var position = session.AssetNodeContainer.GetOrCreateNode(camera.Transform)[nameof(TransformComponent.Position)];
            var original = (Vector3)position.Retrieve()!;
            var draft = original + new Vector3(0.25f, 0, 0);
            using (session.UndoRedoService.CreateTransaction()) position.Update(draft);
            return (scene, position, original, draft, History());
        });
        using var game = Process.GetProcessById(await ctx.RunProject());
        try
        {
            if (await ctx.WaitForGameWindow(game.Id, 60) == IntPtr.Zero) throw new Exception("Player window missing.");
            var capture = Environment.GetEnvironmentVariable("STRIDE_TEST_SCENE_FRAME");
            if (capture != null) await WaitUntil(() => Task.FromResult(File.Exists(capture)));
            await dispatcher.InvokeAsync(() =>
            {
                if (!session.IsSceneSyncPlaying || session.SaveSessionCommand.IsEnabled)
                    throw new Exception("Active Scene Sync did not protect the draft.");
                using (session.UndoRedoService.CreateTransaction()) position.Update(new Vector3(11, 12, 13));
            });
            if (capture != null)
                await WaitUntil(() => dispatcher.InvokeAsync(() => Equals(position.Retrieve(), new Vector3(17, 18, 19))).Task);
            else
                await Task.Delay(500);
        }
        finally { await dispatcher.InvokeAsync(() => studio.Debugging.CancelBuildCommand.Execute()); }
        await game.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        await dispatcher.InvokeAsync(() =>
        {
            if (session.IsSceneSyncPlaying || !scene.IsDirty || !Equals(position.Retrieve(), draft) ||
                !before.SequenceEqual(History())) throw new Exception("Stop lost the draft or its Undo history.");
            session.UndoRedoService.Undo();
            if (!Equals(position.Retrieve(), original)) throw new Exception("Undo lost the original value.");
            session.UndoRedoService.Redo();
            if (!Equals(position.Retrieve(), draft)) throw new Exception("Redo lost the draft.");
            session.UndoRedoService.Undo();
        });
    }

    private static async Task WaitUntil(Func<Task<bool>> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!await ready())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(45)) throw new TimeoutException("Missing game frame or runtime transform.");
            await Task.Delay(100);
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var next in Descendants(child)) yield return next;
        }
    }
}
