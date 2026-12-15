using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Stride.Assets.Presentation.AssetEditors.EntityHierarchyEditor.Game;
using Stride.Assets.Presentation.AssetEditors.EntityHierarchyEditor.ViewModels;
using Stride.Assets.Presentation.AssetEditors.GameEditor.Services;
using Stride.Assets.Presentation.AssetEditors.GameEditor.ViewModels;
using Stride.Assets.Presentation.AssetEditors.SceneEditor.ViewModels;
using Stride.Assets.Presentation.AssetEditors.SceneEditor.Views;
using Stride.Assets.Presentation.ViewModel;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Components.Transactions;
using Stride.Assets.Entities;
using Stride.Core.Reflection;
using Stride.Core.Transactions;
using Stride.Engine;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.Presentation.Dirtiables;
using Stride.Core.Presentation.Services;
using Stride.GameStudio.ViewModels;

using Stride.GameStudio.AssetsEditors;

namespace Stride.GameStudio.Preview;

internal sealed class SceneReloadSession(SessionViewModel session, AssetEditorsManager tabs, LoggerResult log)
{
    private bool disposed;
    internal void Close() => disposed = true;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly PropertyInfo Controller = typeof(GameEditorViewModel).GetProperty("Controller", Instance)!;
    private static readonly FieldInfo SceneThread = typeof(EditorGameController<EntityHierarchyEditorGame>).GetField("sceneGameThread", Instance)!;
    private long replayVersion;
    internal Task ReplayCompletion { get; private set; } = Task.CompletedTask;
    private bool SessionOpen => ReferenceEquals(SessionViewModel.Instance, session) && !disposed;
    private sealed record DeferredHierarchy(HierarchySnapshot Snapshot, Action Detach);
    private readonly ConditionalWeakTable<SceneEditorViewModel, DeferredHierarchy> waitingForVisibility = new();

    // Folders are editor objects. Identify them by their owning entity (or scene) and path.
    private readonly record struct HierarchyKey(AbsoluteId Owner, string? Folder)
    {
        public static HierarchyKey From(EntityHierarchyItemViewModel item) => new(
            item.Owner is SceneRootViewModel root ? new AbsoluteId(root.SceneAsset.Id, Guid.Empty) : item.Owner.Id,
            (item as EntityFolderViewModel)?.Path);
    }

    private sealed record HierarchySnapshot(HierarchyKey[] Selection, Dictionary<HierarchyKey, bool> Branches,
        PropertyGridClicks.HierarchyOffset Scroll)
    {
        // Walk the view models, including descendants hidden by a collapsed or virtualized row.
        private static IEnumerable<EntityHierarchyItemViewModel> Items(SceneEditorViewModel editor) =>
            editor.HierarchyRoot.Children.BreadthFirst(item => item.Children).Prepend(editor.HierarchyRoot);

        public static HierarchySnapshot Capture(SceneEditorViewModel editor) => new(
            editor.SelectedContent.OfType<EntityHierarchyItemViewModel>().Select(HierarchyKey.From).ToArray(),
            Items(editor).Where(item => item.Children.Any()).ToDictionary(HierarchyKey.From, item => item.IsExpanded),
            PropertyGridClicks.CaptureHierarchyOffset(editor));

        public async Task RestoreAsync(SceneEditorViewModel editor)
        {
            var hierarchy = Items(editor).ToDictionary(HierarchyKey.From);
            foreach (var key in Selection)
            {
                if (!hierarchy.TryGetValue(key, out var item)) continue;
                for (var parent = item.Parent; parent is EntityHierarchyItemViewModel ancestor; parent = ancestor.Parent)
                    ancestor.IsExpanded = true;
                editor.SelectedContent.Add(item);
            }

            // Selection can open its ancestors. Reapply the user's branch choices last.
            foreach (var (key, expanded) in Branches)
            {
                if (hierarchy.TryGetValue(key, out var item)) item.IsExpanded = expanded;
            }
            // Stride brings the selection into view and WPF remeasures the expanded rows.
            // Apply the saved offset after both.
            await Application.Current.Dispatcher.InvokeAsync(() => PropertyGridClicks.RestoreHierarchyOffset(editor, Scroll),
                DispatcherPriority.ContextIdle);
        }
    }

    private Task RestoreWhenVisible(SceneEditorView view, HierarchySnapshot hierarchy)
    {
        var editor = (SceneEditorViewModel)view.DataContext;
        if (view.IsVisible) return hierarchy.RestoreAsync(editor);

        // Background tabs keep their place and do not take selection or inspector focus.
        // Keep the snapshot if another reload happens before this tab is first shown.
        waitingForVisibility.Add(editor, new(hierarchy, () => view.IsVisibleChanged -= OnVisible));
        view.IsVisibleChanged += OnVisible;
        return Task.CompletedTask;

        async void OnVisible(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (!view.IsVisible) return;
            view.IsVisibleChanged -= OnVisible;
            waitingForVisibility.Remove(editor);
            try { if (SessionOpen && editor.SceneInitialized) await hierarchy.RestoreAsync(editor); }
            catch (Exception error) { log.Error($"Could not restore the hierarchy for {editor.Asset.Url}.", error); }
        }
    }

    private sealed record SuspendedPreview(AssetEditorsManager.Pending Tab, HierarchySnapshot Hierarchy, Task Retired);

    private sealed class PrepareRedo(Action prepare) : AnonymousDirtyingOperation([], null, prepare)
    {
        internal bool HasReload { get; set; } = true;
        public override bool HasEffect => HasReload;
    }

    internal static async Task WithReplayTabsAsync(IUndoRedoService history, Func<Task> install, Action prepare)
    {
        using var transaction = history.CreateTransaction();
        history.SetName(transaction, "Reload game assemblies");
        // Redo runs forward, Undo runs backward. Preserve the tabs before either swap.
        var redo = new PrepareRedo(prepare);
        history.PushOperation(redo);
        try { await install(); }
        finally
        {
            // Stride discards transactions whose operations all have HasEffect == false.
            // An empty or reverted install must leave the previous Redo branch available.
            redo.HasReload = ((IReadOnlyTransaction)transaction).Operations.Count > 1;
            if (redo.HasReload) history.PushOperation(new AnonymousDirtyingOperation([], prepare, null));
        }
    }

    private SuspendedPreview? Suspend(SceneEditorViewModel editor, SceneViewModel scene, HierarchySnapshot hierarchy)
    {
        var thread = (Thread)SceneThread.GetValue(Controller.GetValue(editor))!;
        if (!editor.PreviewClose(false)) return null;
        if (waitingForVisibility.TryGetValue(editor, out var deferred))
        {
            deferred.Detach();
            waitingForVisibility.Remove(editor);
        }
        var tab = new AssetEditorsManager.Pending(scene);
        // A faulted viewport skips its scheduler until resumed, including the shutdown callback.
        if (editor.LastException != null) editor.ResumeCommand.Execute(null);
        tabs.Suspend(editor, tab);
        return new(tab, hierarchy, thread.IsAlive ? Task.Run(thread.Join) : Task.CompletedTask);
    }

    private async Task RestoreAsync(SuspendedPreview preview)
    {
        if (!SessionOpen) return;
        var manager = session.ServiceProvider.Get<IAssetEditorsManager>();
        var tab = preview.Tab;
        while (SessionOpen && session.GetAssetById(tab.Asset.Id) is SceneViewModel scene &&
               manager.TryGetAssetEditor<AssetEditorsManager.Pending>(scene, out var owner) && owner == tab)
        {
            var version = replayVersion;
            try
            {
                var view = await tabs.ResumeAsync(scene, tab, () => version == replayVersion && SessionOpen);
                if (version != replayVersion && view == null) continue;
                if (SessionOpen && view != null) await RestoreWhenVisible(view, preview.Hierarchy);
            }
            catch (Exception error)
            {
                if (version != replayVersion) continue; // A newer swap superseded this view's initialization.
                log.Error($"Could not restore the scene preview for {scene.Url}.", error);
                if (SessionOpen && manager.TryGetAssetEditor<AssetEditorsManager.Pending>(scene, out owner) && owner == tab)
                    manager.CloseAssetEditorWindow(scene, false);
            }
            break;
        }
    }

    private bool SuspendOpenScenes(List<SuspendedPreview> suspended, SceneEditorViewModel? only = null)
    {
        var manager = session.ServiceProvider.Get<IAssetEditorsManager>();
        // Snapshot the hierarchies before retiring any preview can change selection.
        var scenes = new List<(SceneViewModel Scene, SceneEditorViewModel Editor, HierarchySnapshot Hierarchy)>();
        foreach (var scene in session.AllAssets.OfType<SceneViewModel>())
        {
            if (manager.TryGetAssetEditor<SceneEditorViewModel>(scene, out var editor) && editor.Asset == scene &&
                (only == null || editor == only))
                scenes.Add((scene, editor, waitingForVisibility.TryGetValue(editor, out var previous) ? previous.Snapshot : HierarchySnapshot.Capture(editor)));
        }
        foreach (var (scene, editor, hierarchy) in scenes)
        {
            if (!manager.TryGetAssetEditor<SceneEditorViewModel>(scene, out var current) || current != editor) continue;
            if (Suspend(editor, scene, hierarchy) is not { } preview) return false;
            suspended.Add(preview);
        }
        return true;
    }

    private void PreserveReplayTabs()
    {
        if (!SessionOpen) return;
        replayVersion++;
        var suspended = new List<SuspendedPreview>();
        try { SuspendOpenScenes(suspended); }
        catch (Exception error) { log.Error("Could not preserve scene tabs during script history replay.", error); }
        if (suspended.Count > 0)
            ReplayCompletion = Task.WhenAll(ReplayCompletion, RestoreAfterReplay(suspended));
    }

    private async Task RestoreAfterReplay(List<SuspendedPreview> suspended)
    {
        await Task.WhenAll(suspended.Select(p => p.Retired).Append(session.UndoRedoService.UndoRedoCompletion));
        // The service signals completion inside Undo/Redo. Let its synchronous stack unwind first.
        await Dispatcher.Yield(DispatcherPriority.Normal);
        foreach (var preview in suspended) await RestoreAsync(preview);
    }

    internal async Task InstallAsync(Func<Task> install)
    {
        await ReplayCompletion;
        if (!SessionOpen) return;
        var suspended = new List<SuspendedPreview>();
        try
        {
            if (!SuspendOpenScenes(suspended)) throw new InvalidOperationException("An open scene could not release its preview.");
            await Task.WhenAll(suspended.Select(preview => preview.Retired));
            if (SessionOpen) await WithReplayTabsAsync(session.UndoRedoService, install, PreserveReplayTabs);
        }
        finally
        {
            foreach (var preview in suspended) await RestoreAsync(preview);
        }
    }
}
