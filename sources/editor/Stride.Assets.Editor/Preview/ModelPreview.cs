// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Stride.Assets.Models;
using Stride.Core.Assets;
using Stride.Core.Mathematics;
using Stride.Editor.Annotations;
using Stride.Editor.Preview;
using Stride.Engine;
using Stride.Rendering;
using Stride.Rendering.Compositing;

namespace Stride.Assets.Editor.Preview;

/// <summary>
/// An implementation of the <see cref="AssetPreview"/> that can preview models. It reads only the compiled model, so it
/// is also the base of the preview of other model assets.
/// </summary>
[AssetPreview<ModelAsset>]
public class ModelPreview : PreviewFromEntity<Asset>
{
    private readonly object lodLock = new();
    private int? forcedLodLevel;
    private GraphicsCompositor? compositor;

    /// <summary>
    /// Called from the preview game with the LOD state of the model.
    /// </summary>
    internal Action<ModelPreviewLodState>? UpdateViewModelLod { get; set; }

    /// <summary>
    /// Draws the given LOD level in this preview only, or picks by Screen size when <c>null</c>.
    /// </summary>
    public void SetForcedLodLevel(int? level)
    {
        lock (lodLock)
            forcedLodLevel = level;
    }

    /// <inheritdoc/>
    protected override async Task Initialize()
    {
        await base.Initialize();

        Game.Script.AddTask(UpdateLodLoop);
    }

    /// <inheritdoc/>
    protected override GraphicsCompositor GetGraphicsCompositor()
    {
        compositor = base.GetGraphicsCompositor();
        return compositor;
    }

    /// <inheritdoc/>
    protected override PreviewEntity CreatePreviewEntity()
    {
        var modelLocation = AssetItem.Location;
        // load the created material and the model from the data base
        var model = LoadAsset<Model>(modelLocation);

        // create the entity, create and set the model component
        var entity = new Entity { Name = "Preview Entity of model: " + modelLocation };
        entity.Add(new ModelComponent { Model = model });

        var previewEntity = new PreviewEntity(entity);

        previewEntity.Disposed += () => UnloadAsset(model);

        return previewEntity;
    }

    private async Task UpdateLodLoop()
    {
        while (IsRunning)
        {
            await Game.Script.NextFrame();

            lock (lodLock)
                compositor!.RenderSystem.ForcedLodLevel = forcedLodLevel;

            PublishLodState();
        }
    }

    private void PublishLodState()
    {
        var entity = PreviewEntity?.Entity;
        var modelComponent = entity?.Get<ModelComponent>();
        var processor = Game.SceneSystem.SceneInstance.GetProcessor<ModelRenderProcessor>();
        if (UpdateViewModelLod == null || modelComponent?.Model == null || processor == null || !processor.RenderModels.TryGetValue(modelComponent, out var renderModel)
            // The processor counts the levels when it first draws the model
            || renderModel.LodLevelCount == 0)
            return;

        var model = modelComponent.Model;
        if (model.Meshes.Count == 0 || compositor!.Game is not SceneCameraRenderer cameraRenderer)
            return;

        var camera = cameraRenderer.Camera.Camera;
        if (camera == null)
            return;

        Matrix4x4.InvertSafe(camera.ViewMatrix, out var viewInverse);
        var viewPosition = viewInverse.Translation;
        var screenSize = VisibilityGroup.ComputeScreenSize(camera.ProjectionMatrix, viewPosition, renderModel.BoundingSphere);
        var drawnLevel = renderModel.GetLodLevel(cameraRenderer.RenderView);

        UpdateViewModelLod(ModelPreviewLodState.Create(renderModel.LodLevelCount, model.Lods, screenSize, drawnLevel));
    }
}

/// <summary>
/// What the preview of a model shows about its LOD levels.
/// </summary>
/// <param name="LevelCount">The number of LOD levels of the model.</param>
/// <param name="EntryCount">The number of entries in <see cref="ModelAsset.Lods"/>.</param>
/// <param name="LastDrawnLevel">The coarsest level which a Screen size can select.</param>
/// <param name="HasCullSize">Whether the model is not drawn below some Screen size.</param>
/// <param name="ScreenSize">The Screen size of the model in the preview.</param>
/// <param name="DrawnLevel">The level which the preview draws, or -1 when the model is culled.</param>
internal readonly record struct ModelPreviewLodState(int LevelCount, int EntryCount, int LastDrawnLevel, bool HasCullSize, float ScreenSize, int DrawnLevel)
{
    /// <summary>
    /// Creates the state with the rules which the renderer applies to the entries.
    /// </summary>
    public static ModelPreviewLodState Create(int levelCount, IReadOnlyList<ModelLod> lods, float screenSize, int drawnLevel)
    {
        var lastLevel = levelCount - 1;

        // An entry which is 0 or missing stops the levels there
        var lastDrawnLevel = 0;
        while (lastDrawnLevel < lastLevel && lastDrawnLevel < lods.Count && lods[lastDrawnLevel].ScreenSize > 0)
            lastDrawnLevel++;

        var hasCullSize = lastDrawnLevel == lastLevel && lastLevel < lods.Count && lods[lastLevel].ScreenSize > 0;

        return new ModelPreviewLodState(levelCount, lods.Count, lastDrawnLevel, hasCullSize, screenSize, drawnLevel);
    }
}
