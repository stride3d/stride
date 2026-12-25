// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Stride.Assets.Editor.ViewModels;
using Stride.Assets.Presentation.ViewModels;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.BuildEngine;
using Stride.Core.Extensions;
using Stride.Core.Mathematics;
using Stride.Editor.EditorGame.Game;
using Stride.Engine;
using Stride.Engine.Design;
using Stride.Input;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.Sprites;
using Stride.Assets.Editor.AssetEditors.EntityHierarchyEditor.Game;
using Stride.Assets.Editor.AssetEditors.EntityHierarchyEditor.Tools;
using Stride.Assets.Editor.EditorGame.Tools;
using Stride.Assets.Editor.AssetEditors.GameEditor.Game;
using Stride.Assets.Editor.AssetEditors.GameEditor.Services;
using Stride.Assets.Editor.AssetEditors.Gizmos;
using Stride.Assets.Editor.SceneEditor;
using System.Numerics;

namespace Stride.Assets.Editor.EditorGame;

/// <summary>
/// Selects the entities of the scene editor in its game: the entities selected in the hierarchy show selected in the game
/// (their gizmos, the wireframe of their models), and a click in the game selects the entity under the mouse in the
/// hierarchy, Ctrl+click adds it to the selection or removes it. The tools of the view decide which clicks select
/// (<see cref="Tools.EditorGameToolService"/>).
/// </summary>
/// <remarks>
/// The cross-platform counterpart of the WPF <c>EditorGameEntitySelectionService</c>. The scene roots are not selected in
/// the game.
/// </remarks>
[EditorGameService(typeof(EntityHierarchyEditorController), Order = 200)]
public sealed class EditorGameEntitySelectionService : EditorGameMouseServiceBase, IEditorGameEntitySelectionService, IEditorGameSelectionViewModelService
{
    private static readonly Logger Log = GlobalLogger.GetLogger(nameof(EditorGameEntitySelectionService));

    private readonly EntityHierarchyEditorController controller;
    private readonly EntityHierarchyEditorViewModel editor;
    private readonly EntitySelection selection = new();
    private PickingSceneRenderer? entityPicker;
    private EntityHierarchyEditorGame? game;

    public EditorGameEntitySelectionService(EntityHierarchyEditorController controller, EntityHierarchyEditorViewModel editor)
    {
        this.controller = controller;
        this.editor = editor;
    }

    /// <inheritdoc/>
    public override bool IsControllingMouse { get; protected set; }

    /// <inheritdoc/>
    public int SelectedIdCount => selection.Count;

    /// <inheritdoc/>
    public int SelectedRootIdCount => selection.RootCount;

    /// <inheritdoc/>
    /// <remarks>
    /// Shown by default, as in the default WPF scene settings.
    /// </remarks>
    public bool DisplaySelectionMask { get; set; } = true;

    /// <inheritdoc/>
    public event EventHandler<EntitySelectionEventArgs>? SelectionUpdated;

    /// <inheritdoc/>
    public override IEnumerable<Type> Dependencies { get { yield return typeof(IEditorGameComponentGizmoService); } }

    private IEditorGameComponentGizmoService Gizmos => Services.Get<IEditorGameComponentGizmoService>();

    /// <inheritdoc/>
    public IReadOnlyCollection<AbsoluteId> GetSelectedIds() => selection.GetSelectedIds();

    /// <inheritdoc/>
    public IReadOnlyCollection<AbsoluteId> GetSelectedRootIds() => selection.GetSelectedRootIds();

    /// <inheritdoc/>
    public EntityPickingResult Pick()
    {
        return entityPicker?.Pick() ?? default;
    }

    /// <summary>
    /// Finds the entity under the mouse (game thread): the entity of a component gizmo, else the entity of the picked
    /// mesh or sprite, or the picked instance of an instancing entity.
    /// </summary>
    /// <param name="pickingResult">The result of the picking of the meshes and sprites.</param>
    /// <returns>The entity under the mouse, or <c>null</c>.</returns>
    public Entity? GetEntityUnderMouse(out EntityPickingResult pickingResult)
    {
        pickingResult = Pick();
        if (Gizmos.GetContentEntityUnderMouse() is { } gizmoEntity)
            return gizmoEntity;

        var entity = pickingResult.Entity;
        // Check for instancing
        if (entity?.Get<InstancingComponent>() is { Enabled: true, Type: InstancingEntityTransform instancing })
            entity = instancing.GetInstanceAt(pickingResult.InstanceId)?.Entity ?? entity;
        return entity;
    }

    /// <summary>
    /// Selects the clicked entity in the hierarchy (game thread), as a click in the WPF scene editor: a click on an entity
    /// selects it alone, a click elsewhere empties the selection, and Ctrl+click adds the entity to the selection or
    /// removes it.
    /// </summary>
    /// <param name="entity">The clicked entity, or <c>null</c> for a click on an empty area.</param>
    /// <param name="addToSelection">Whether Ctrl is down.</param>
    public void Select(Entity? entity, bool addToSelection)
    {
        switch (entity, addToSelection)
        {
            case (null, true):
                // Ctrl + click on an empty area: do nothing
                break;
            case (null, false):
                Clear();
                break;
            case (_, false):
                Set(entity);
                break;
            case (_, true) when selection.Contains(controller.GetAbsoluteId(entity)):
                Remove(entity);
                break;
            default:
                Add(entity);
                break;
        }
    }

    /// <summary>
    /// Selects the entities that a rectangle drawn in the view holds (game thread), as one change of the selection of the
    /// hierarchy: an entity with models (its own or its descendants') when their whole bounding box is in the rectangle,
    /// any other entity when its position is. Only the entities that can be selected count.
    /// </summary>
    /// <param name="rectangle">The rectangle, in normalized view coordinates.</param>
    /// <param name="mode">How the rectangle changes the selection.</param>
    /// <param name="viewProjection">The view and projection matrices of the camera of the view.</param>
    public void SelectInRectangle(RectangleF rectangle, RectangleSelectionMode mode, Matrix4x4 viewProjection)
    {
        var ids = new List<AbsoluteId>();
        foreach (var entity in ContentEntities())
        {
            var id = controller.GetAbsoluteId(entity);
            if (selection.IsSelectable(id) && IsInRectangle(entity, rectangle, viewProjection))
                ids.Add(id);
        }
        if (ids.Count == 0 && mode != RectangleSelectionMode.Replace)
            return;

        UpdateHierarchySelection(selectedContent =>
        {
            var items = ids.Select(FindElement).OfType<EntityViewModel>().Where(x => x.IsSelectable).Cast<object>().ToList();
            RectangleSelection.Apply(selectedContent, items, mode);
        });
    }

    /// <summary>
    /// Indicates whether a rectangle of the view holds an entity: the world bounding box of its models and of the models of
    /// its descendants, or its position when none of them has a model (a light, a camera, an empty entity).
    /// </summary>
    internal static bool IsInRectangle(Entity entity, RectangleF rectangle, Matrix4x4 viewProjection)
    {
        if (SceneEditingGeometry.GetModelBounds(entity) is { } bounds)
            return RectangleSelection.Contains(rectangle, bounds, viewProjection);
        return RectangleSelection.Contains(rectangle, entity.Transform.WorldMatrix.Translation, viewProjection);
    }

    /// <summary>
    /// The entities of the edited scene and of its loaded child scenes, or of the edited prefab (game thread), without the
    /// anchors the game adds for the child scenes.
    /// </summary>
    internal IEnumerable<Entity> ContentEntities()
    {
        if (Game.ContentScene is not { } contentScene)
            return [];
        return new[] { contentScene }.BreadthFirst(x => x.Children)
            .SelectMany(x => x.Entities)
            .Where(x => !IsSceneAnchor(x))
            .BreadthFirst(x => x.Transform.Children.Select(y => y.Entity))
            .Distinct();
    }

    /// <summary>
    /// Indicates whether an entity is the anchor the game adds to a scene for one of its child scenes: it has the identifier
    /// of that child scene, and belongs to no asset.
    /// </summary>
    internal static bool IsSceneAnchor(Entity entity)
    {
        return entity.Scene is { } scene && scene.Children.Any(x => x.Id == entity.Id);
    }

    /// <summary>
    /// The time <see cref="DuplicateSelection"/> waits for the game to select the copies.
    /// </summary>
    internal TimeSpan DuplicateSelectionTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <inheritdoc/>
    /// <remarks>
    /// Ctrl+drag with a gizmo: the copies are made in the hierarchy (UI thread), and the task completes once the game
    /// selects them, so that the gizmo moves the copies. When they are not selected in time, the gizmo cancels the drag:
    /// nothing moves, and the copies stay where the originals are.
    /// </remarks>
    public async Task<bool> DuplicateSelection(CancellationToken cancellationToken = default)
    {
        var duplicatedIds = new HashSet<AbsoluteId>();
        var selectedIds = new HashSet<AbsoluteId>();
        var tcs = new TaskCompletionSource<bool>();

        void Callback(object? sender, EntitySelectionEventArgs e)
        {
            bool copiesSelected;
            lock (duplicatedIds)
            {
                selectedIds = e.NewSelection.Select(controller.GetAbsoluteId).ToHashSet();
                // The selection is emptied first, then the copies are selected. Both updates can come before the ids
                // of the copies are known: an empty selection must not complete the task then.
                copiesSelected = duplicatedIds.Count > 0 && selectedIds.SetEquals(duplicatedIds);
            }
            if (copiesSelected)
                tcs.TrySetResult(true);
        }

        SelectionUpdated += Callback;
        try
        {
            var result = await editor.Dispatcher.InvokeAsync(() => editor.DuplicateSelectedEntities().Select(x => x.Id).ToList());
            if (result.Count == 0)
                return false;

            bool copiesSelected;
            lock (duplicatedIds)
            {
                duplicatedIds.AddRange(result);
                copiesSelected = selectedIds.SetEquals(duplicatedIds);
            }
            if (copiesSelected)
                tcs.TrySetResult(true);
            try
            {
                await tcs.Task.WaitAsync(DuplicateSelectionTimeout, cancellationToken);
            }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException)
            {
                Log.Warning($"The copies of the selection were not selected {(e is TimeoutException ? $"within {DuplicateSelectionTimeout.TotalSeconds:0.###} seconds" : "before the drag was canceled")}: the drag is canceled, and nothing moves.");
                return false;
            }
            return true;
        }
        finally
        {
            SelectionUpdated -= Callback;
        }
    }

    /// <inheritdoc/>
    public override ValueTask DisposeAsync()
    {
        EnsureNotDestroyed(nameof(EditorGameEntitySelectionService));

        editor.SelectedContent.CollectionChanged -= SelectedContentChanged;
        SelectionUpdated -= UpdateGizmoSelection;
        if (game?.SceneSystem.SceneInstance is { } sceneInstance)
        {
            sceneInstance.EntityAdded -= CacheEntity;
            sceneInstance.EntityRemoved -= UncacheEntity;
            sceneInstance.ComponentChanged -= UpdateCachedComponent;
        }
        return base.DisposeAsync();
    }

    /// <inheritdoc/>
    public override void RegisterScene(Scene scene)
    {
        base.RegisterScene(scene);
        entityPicker?.CacheScene(scene, true);

        var sceneInstance = Game.SceneSystem.SceneInstance;
        sceneInstance.EntityAdded += CacheEntity;
        sceneInstance.EntityRemoved += UncacheEntity;
        sceneInstance.ComponentChanged += UpdateCachedComponent;
        SelectionUpdated += UpdateGizmoSelection;
    }

    /// <inheritdoc/>
    public override void UpdateGraphicsCompositor(EditorServiceGame editorGame)
    {
        base.UpdateGraphicsCompositor(editorGame);

        var pickingRenderStage = new RenderStage("Picking", "Picking") { Filter = new PickingFilter(this) };
        editorGame.SceneSystem.GraphicsCompositor.RenderStages.Add(pickingRenderStage);

        // Meshes
        if (editorGame.SceneSystem.GraphicsCompositor.RenderFeatures.OfType<MeshRenderFeature>().FirstOrDefault() is { } meshRenderFeature)
        {
            meshRenderFeature.RenderFeatures.Add(new PickingRenderFeature());
            meshRenderFeature.RenderStageSelectors.Add(new SimpleGroupToRenderStageSelector
            {
                EffectName = EditorGraphicsCompositorHelper.EditorForwardShadingEffect + ".Picking",
                RenderStage = pickingRenderStage,
                RenderGroup = RenderGroupMask.All,
            });
        }

        // Sprites
        if (editorGame.SceneSystem.GraphicsCompositor.RenderFeatures.OfType<SpriteRenderFeature>().FirstOrDefault() is { } spriteRenderFeature)
        {
            spriteRenderFeature.RenderStageSelectors.Add(new SimpleGroupToRenderStageSelector
            {
                EffectName = "Test",
                RenderStage = pickingRenderStage,
                RenderGroup = RenderGroupMask.All,
            });
        }

        var editorCompositor = (EditorTopLevelCompositor)editorGame.SceneSystem.GraphicsCompositor.Game;
        editorCompositor.PostGizmoCompositors.Add(entityPicker = new PickingSceneRenderer { PickingRenderStage = pickingRenderStage });

        if (((EntityHierarchyEditorGame)editorGame).ContentScene is { } contentScene)
            entityPicker.CacheScene(contentScene, true);
    }

    /// <inheritdoc/>
    public void AddSelectable(AbsoluteId id)
    {
        controller.EnsureAssetAccess();
        selection.AddSelectable(id);
        // The entity may already be selected in the hierarchy
        if (FindElement(id) is { } entity && editor.SelectedContent.Contains(entity))
        {
            var oldSelectionIds = selection.GetSelectedRootIds();
            if (selection.Add(entity))
                RaiseSelectionUpdated(oldSelectionIds);
        }
    }

    /// <inheritdoc/>
    public void RemoveSelectable(AbsoluteId id)
    {
        controller.EnsureAssetAccess();
        selection.RemoveSelectable(id);
        // The entity may be selected
        if (FindElement(id) is { } entity)
        {
            var oldSelectionIds = selection.GetSelectedRootIds();
            if (selection.Remove(entity))
                RaiseSelectionUpdated(oldSelectionIds);
        }
    }

    /// <inheritdoc/>
    protected override Task<bool> Initialize(EditorServiceGame editorGame)
    {
        game = (EntityHierarchyEditorGame)editorGame;

        editor.SelectedContent.CollectionChanged += SelectedContentChanged;
        return Task.FromResult(true);
    }

    private EntityHierarchyEditorGame Game => game ?? throw new InvalidOperationException("The service is not initialized.");

    private void CacheEntity(object? sender, Entity entity) => entityPicker?.CacheEntity(entity, false);

    private void UncacheEntity(object? sender, Entity entity) => entityPicker?.UncacheEntity(entity, false);

    private void UpdateCachedComponent(object? sender, EntityComponentEventArgs e)
    {
        if (e.PreviousComponent != null)
            entityPicker?.UncacheEntityComponent(e.PreviousComponent);
        if (e.NewComponent != null)
            entityPicker?.CacheEntityComponent(e.NewComponent);
    }

    /// <summary>
    /// Empties the selection of the hierarchy.
    /// </summary>
    private void Clear()
    {
        if (selection.Count == 0)
            return;

        UpdateHierarchySelection(selectedContent => selectedContent.Clear());
    }

    /// <summary>
    /// Selects the given entity alone in the hierarchy.
    /// </summary>
    private void Set(Entity entity)
    {
        var entityId = controller.GetAbsoluteId(entity);
        if (!selection.IsSelectable(entityId) || selection.Count == 1 && selection.Contains(entityId))
            return;

        UpdateHierarchySelection(selectedContent =>
        {
            selectedContent.Clear();
            if (FindElement(entityId) is { } viewModel)
                selectedContent.Add(viewModel);
        });
    }

    /// <summary>
    /// Adds the given entity to the selection of the hierarchy.
    /// </summary>
    private void Add(Entity entity)
    {
        var entityId = controller.GetAbsoluteId(entity);
        if (!selection.IsSelectable(entityId) || selection.Contains(entityId))
            return;

        UpdateHierarchySelection(selectedContent =>
        {
            if (FindElement(entityId) is { IsSelectable: true } viewModel)
                selectedContent.Add(viewModel);
        });
    }

    /// <summary>
    /// Removes the given entity from the selection of the hierarchy.
    /// </summary>
    private void Remove(Entity entity)
    {
        var entityId = controller.GetAbsoluteId(entity);
        if (!selection.Contains(entityId))
            return;

        UpdateHierarchySelection(selectedContent =>
        {
            if (FindElement(entityId) is { } viewModel)
                selectedContent.Remove(viewModel);
        });
    }

    /// <summary>
    /// Changes the selection of the hierarchy (UI thread), keeping the mouse until it is done.
    /// </summary>
    private void UpdateHierarchySelection(Action<ICollection<object>> update)
    {
        IsControllingMouse = true;
        editor.Dispatcher.InvokeAsync(() =>
        {
            update(editor.SelectedContent);
            controller.InvokeAsync(() => IsControllingMouse = false);
        });
    }

    private void SelectedContentChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var oldSelectionIds = selection.GetSelectedRootIds();
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                foreach (var element in e.NewItems!.OfType<EntityHierarchyItemViewModel>().SelectMany(SelectedElements))
                    selection.Add(element);
                break;
            case NotifyCollectionChangedAction.Remove:
                foreach (var element in e.OldItems!.OfType<EntityHierarchyItemViewModel>().SelectMany(SelectedElements))
                    selection.Remove(element);
                break;
            case NotifyCollectionChangedAction.Reset:
                selection.Clear();
                break;
            default:
                throw new NotSupportedException($"The selection doesn't support the {e.Action} change.");
        }
        RaiseSelectionUpdated(oldSelectionIds);
    }

    /// <summary>
    /// Gets what the game selects for an item selected in the hierarchy, as in the WPF scene editor: a child scene as a
    /// whole, which its gizmo moves, or the entities of an entity or of a folder.
    /// </summary>
    private static IEnumerable<EntityHierarchyElementViewModel> SelectedElements(EntityHierarchyItemViewModel item)
    {
        return item is SceneRootViewModel root ? [root] : item.InnerSubEntities;
    }

    /// <summary>
    /// Finds the entity, or the scene, of the given id.
    /// </summary>
    private EntityHierarchyElementViewModel? FindElement(AbsoluteId id)
    {
        return editor.FindPartViewModel(id) as EntityHierarchyElementViewModel;
    }

    private void RaiseSelectionUpdated(IReadOnlyCollection<AbsoluteId> oldSelectionIds)
    {
        var newSelectionIds = selection.GetSelectedRootIds();
        controller.InvokeAsync(() =>
        {
            var oldSelection = oldSelectionIds.Select(controller.FindGameSidePart).OfType<Entity>().ToList();
            var newSelection = newSelectionIds.Select(controller.FindGameSidePart).OfType<Entity>().ToList();
            SelectionUpdated?.Invoke(this, new EntitySelectionEventArgs(oldSelection, newSelection));
        });
    }

    /// <summary>
    /// Shows the gizmos of the selected entities and of their children selected (game thread).
    /// </summary>
    private void UpdateGizmoSelection(object? sender, EntitySelectionEventArgs e)
    {
        var previousSelection = SelfAndDescendants(e.OldSelection).ToHashSet();
        var newSelection = SelfAndDescendants(e.NewSelection).ToHashSet();
        previousSelection.ExceptWith(newSelection);

        foreach (var entity in previousSelection)
        {
            Gizmos.UpdateGizmoEntitiesSelection(entity, false);
        }
        foreach (var entity in newSelection)
        {
            Gizmos.UpdateGizmoEntitiesSelection(entity, true);
        }
    }

    private static IEnumerable<Entity> SelfAndDescendants(IEnumerable<Entity> entities)
    {
        return entities.BreadthFirst(x => x.Transform.Children.Select(y => y.Entity));
    }

    /// <summary>
    /// Picks only the selectable entities.
    /// </summary>
    private sealed class PickingFilter(EditorGameEntitySelectionService service) : RenderStageFilter
    {
        public override bool IsVisible(RenderObject renderObject, RenderView renderView, RenderViewStage renderViewStage)
        {
            return (renderObject.Source as EntityComponent)?.Entity is { } entity && service.selection.IsSelectable(service.controller.GetAbsoluteId(entity));
        }
    }
}
