using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using Stride.Core.Assets.Editor.Services;
using Stride.GameStudio.AssetsEditors;
using Stride.Assets.Entities;
using Stride.Assets.Presentation.ViewModel;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.GameStudio.AutoTesting;
using Stride.GameStudio.ViewModels;

namespace Stride.Editor.Tests;

[UITest]
public sealed class StockProjectReload : IUITest
{
    public async Task Run(IUITestContext ctx)
    {
        if (!await ctx.WaitForWindow("GameStudioWindow", 90) || await ctx.OpenAssetEditor("MainScene") is null)
            throw new Exception("The stock scene did not open.");
        var session = GameStudioViewModel.GameStudio.Session;
        var root = Path.GetDirectoryName(Path.GetFullPath(session.SessionFilePath.ToString()))!;
        if (!string.Equals(root, Environment.GetEnvironmentVariable("STRIDE_TEST_DISPOSABLE_PROJECT"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This test requires a disposable generated project.");
        var script = Directory.GetFiles(root, "BasicCameraController.cs", SearchOption.AllDirectories).Single();
        var disk = File.ReadAllBytes(script);
        var decoder = new System.Text.UTF8Encoding(false);
        var source = decoder.GetString(disk);
        const string opening = "public class BasicCameraController : SyncScript";
        var start = source.IndexOf(opening, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException("Expected the stock camera script.");
        var changed = decoder.GetBytes(source.Insert(source.IndexOf('{', start) + 1, "\n    public static int PreviewRevision() => 443;\n"));
        var ui = Application.Current.Dispatcher;
        var project = await ui.InvokeAsync(() => session.LocalPackages.SelectMany(p => p.Package.LoadedAssemblies)
            .Single(p => p.Assembly?.GetTypes().Any(t => t.Name == "BasicCameraController") == true));
        var original = project.Assembly;
        var scene = await ui.InvokeAsync(() => session.AllAssets.OfType<SceneViewModel>().Single(x => x.Url.EndsWith("MainScene")));
        var position = await ui.InvokeAsync(() =>
        {
            var camera = ((SceneAsset)scene.AssetItem.Asset).Hierarchy.Parts.Values.Select(p => p.Entity).Single(e => e.Name == "Camera");
            var node = session.AssetNodeContainer.GetOrCreateNode(camera.Transform)[nameof(TransformComponent.Position)];
            using (session.UndoRedoService.CreateTransaction()) node.Update(new Vector3(6, 7, 8));
            EditorSettings.AskBeforeReloadingAssemblies.SetValue(false);
            EditorSettings.AutoReloadAssemblies.SetValue(true);
            return node;
        });
        try
        {
            var ready = Stopwatch.StartNew();
            while (!await ui.InvokeAsync(() => GameStudioViewModel.GameStudio.Debugging.ScriptWatcherReady))
            {
                if (ready.Elapsed > TimeSpan.FromSeconds(90)) throw new TimeoutException("The script watcher did not initialize.");
                await Task.Delay(150);
            }
            File.WriteAllBytes(script, changed);
            var timer = Stopwatch.StartNew();
            while (await ui.InvokeAsync(() => ReferenceEquals(project.Assembly, original) || !GameStudioViewModel.GameStudio.Debugging.StartProjectCommand.IsEnabled))
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(100)) throw new TimeoutException("The watcher did not install the script revision.");
                await Task.Delay(150);
            }
            var debugging = GameStudioViewModel.GameStudio.Debugging;
            var next = await ui.InvokeAsync(() => project.Assembly);
            async Task CheckPlay()
            {
                await ui.InvokeAsync(() =>
                {
                    var editors = (AssetEditorsManager)session.ServiceProvider.Get<IAssetEditorsManager>();
                    if (editors.SelectedScene != scene) throw new Exception("The script swap lost the selected scene.");
                    debugging.SceneSyncEnabled = true;
                });
                using var player = Process.GetProcessById(await ctx.RunProject());
                try
                {
                    if (await ctx.WaitForGameWindow(player.Id) == IntPtr.Zero)
                        throw new Exception("Play after script replay produced no game window.");
                }
                finally { await ui.InvokeAsync(() => debugging.CancelBuildCommand.Execute()); }
                await player.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }

            await ui.InvokeAsync(() =>
            {
                if (!next.IsCollectible || (int?)next.GetTypes().Single(t => t.Name == "BasicCameraController").GetMethod("PreviewRevision")?.Invoke(null,null) != 443)
                    throw new Exception("The expected collectible revision was not active.");
                session.UndoRedoService.Undo();
                if (!ReferenceEquals(project.Assembly, original) || !scene.IsDirty || !Equals(position.Retrieve(), new Vector3(6, 7, 8)))
                    throw new Exception("Script Undo lost the authored draft or the original image.");
            });
            await CheckPlay();
            await ui.InvokeAsync(() => session.UndoRedoService.Redo());
            await CheckPlay();
            await ui.InvokeAsync(() =>
            {
                if (!ReferenceEquals(project.Assembly, next)) throw new Exception("Script Redo lost the installed image.");
                session.UndoRedoService.Undo();
                session.UndoRedoService.Undo();
            });
        }
        finally
        {
            if (File.ReadAllBytes(script).SequenceEqual(changed)) File.WriteAllBytes(script, disk);
        }
    }
}
