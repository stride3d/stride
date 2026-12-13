using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using Stride.Core;
using Stride.Assets.Presentation.AssetEditors.SceneEditor.ViewModels;
using Stride.Assets.Presentation.AssetEditors.SceneEditor.Views;
using Stride.Assets.Presentation.ViewModel;
using Stride.Core.Assets.Editor.ViewModel;

namespace Stride.GameStudio.AssetsEditors;

internal sealed partial class AssetEditorsManager
{
    internal sealed class Pending(SceneViewModel asset) : AssetEditorViewModel(asset)
    {
        public override Task<bool> Initialize() => Task.FromResult(true);

        // The native assembly transaction asks all affected editors to close. This editor
        // has no game objects. Ordinary tab close and session shutdown still use the manager.
        public override bool PreviewClose(bool? save) => save != false ||
            !(UndoRedoService.TransactionInProgress || UndoRedoService.UndoRedoInProgress);
    }

    internal void Suspend(SceneEditorViewModel editor, Pending pending)
    {
        var pane = assetEditors[editor];
        var oldView = pane.Content;
        var status = new TextBlock
        {
            Text = "Reloading scene preview…",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            DataContext = pending,
        };
        pane.Content = status;
        assetEditors.Add(pending, pane);
        openedAssets[pending.Asset] = pending;
        assetEditors.Remove(editor);
        // The native cleanup now disposes only the old editor and its scene subscriptions.
        RemoveEditor(editor);
        (oldView as IDestroyable)?.Destroy();
    }

    internal async Task<SceneEditorView?> ResumeAsync(SceneViewModel scene, Pending pending, Func<bool> stillCurrent)
    {
        if (!assetEditors.TryGetValue(pending, out var pane)) return null; // The user closed the tab during reload.
        var editor = new SceneEditorViewModel(scene);
        bool releaseEditor = true;
        try
        {
            var view = new SceneEditorView { DataContext = editor };
            if (!await view.InitializeEditor(editor))
            {
                // InitializeEditor destroys the failed preview itself.
                releaseEditor = false;
                throw new InvalidOperationException("GameStudio could not initialize the scene preview.");
            }
            if ((!assetEditors.TryGetValue(pending, out var current) || current != pane) || !stillCurrent()) return null;

            pane.Content = view;
            IMultipleAssetEditorViewModel multi = editor;
            NotifyCollectionChangedEventHandler changed = (_, args) => MultiEditorOpenAssetsChanged(multi, args);
            registeredHandlers.Add(multi, changed);
            multi.OpenedAssets.CollectionChanged += changed;
            assetEditors.Add(editor, pane);
            openedAssets[scene] = editor;
            assetEditors.Remove(pending);
            releaseEditor = false;
            pending.Destroy();
            return view;
        }
        finally
        {
            if (releaseEditor) editor.Destroy();
        }
    }
}
