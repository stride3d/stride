// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Rendering;
using System.Numerics;

namespace Stride.Engine.Tests;

/// <summary>
/// Drives the visibility pass of one opaque stage frame by frame, without a GPU.
/// </summary>
internal sealed class LodScene : IDisposable
{
    private readonly VisibilityGroup visibility;
    private readonly RenderStage opaque = new("Opaque", "Main");
    private readonly ModelRenderProcessor processor;
    private readonly List<ModelComponent> components = new();

    /// <summary>
    /// The first component added to the scene.
    /// </summary>
    public ModelComponent Component => components[0];

    public IReadOnlyList<ModelComponent> Components => components;

    public RenderView Camera { get; } = new();

    public RenderSystem System { get; } = new();

    public LodScene()
    {
        visibility = new VisibilityGroup(System);
        System.RenderStages.Add(opaque);

        var feature = new MeshRenderFeature();
        feature.RenderStageSelectors.Add(new MeshTransparentRenderStageSelector
        {
            OpaqueRenderStage = opaque,
            EffectName = "Main",
        });
        System.RenderFeatures.Add(feature);

        processor = new ModelRenderProcessor { VisibilityGroup = visibility };
    }

    public LodScene(Model model) : this()
    {
        Add(model);
        Update();
    }

    /// <summary>
    /// Adds an entity with a model. It is drawn from the next <see cref="Update"/>.
    /// </summary>
    public ModelComponent Add(Model model, Vector3 position = default, float scale = 1)
    {
        var component = new ModelComponent(model);
        var entity = new Entity { component };
        entity.Transform.Position = position;
        entity.Transform.Scale = new Vector3(scale);
        processor.ProcessEntityComponent(entity, component, false);
        components.Add(component);
        return component;
    }

    /// <summary>
    /// Adds a render object which no component of the scene owns.
    /// </summary>
    public void Add(RenderObject renderObject) => visibility.RenderObjects.Add(renderObject);

    /// <summary>
    /// Applies the transforms and the skeletons of all entities to what the next collection sees.
    /// </summary>
    public void Update()
    {
        foreach (var component in components)
        {
            component.Entity.Transform.UpdateWorldMatrix();
            component.Update(component.Entity.Transform);
        }
        processor.Draw(null);
    }

    /// <summary>
    /// Collects one frame with the camera looking at the origin, and returns the LOD levels of the collected meshes.
    /// </summary>
    public int[] CollectLevels(float distance, float fieldOfView = MathUtil.PiOverTwo, float roll = 0, float aspectRatio = 1)
    {
        Place(Camera, distance, fieldOfView, roll, aspectRatio);
        var levels = Collect(Camera);
        System.Reset();
        return levels;
    }

    /// <summary>
    /// Collects one frame with an orthographic camera which is 10 from the origin and twice as wide as it is high.
    /// </summary>
    public int[] CollectOrthographicLevels(float height, float roll = 0)
    {
        Place(Camera, 10);
        Camera.Projection = Matrix4x4.CreateOrthographic(2 * height, height, 0.1f, 100) * Matrix4x4.CreateRotationZ(roll);
        Camera.ViewProjection = Camera.View * Camera.Projection;
        var levels = Collect(Camera);
        System.Reset();
        return levels;
    }

    /// <summary>
    /// Makes a view look at the origin.
    /// </summary>
    public static void Place(RenderView view, float distance, float fieldOfView = MathUtil.PiOverTwo, float roll = 0, float aspectRatio = 1)
    {
        view.View = Matrix4x4.CreateLookAt(new Vector3(0, 0, distance), Vector3.Zero, Vector3.UnitY);
        view.Projection = Matrix4x4.CreatePerspectiveFieldOfView(fieldOfView, aspectRatio, 0.1f, 100) * Matrix4x4.CreateRotationZ(roll);
        view.ViewProjection = view.View * view.Projection;
        view.NearClipPlane = 0.1f;
        view.FarClipPlane = 100;
    }

    /// <summary>
    /// Collects a view in the current frame, and returns the LOD levels of the collected meshes.
    /// </summary>
    public int[] Collect(RenderView view)
    {
        AddToFrame(view);
        visibility.TryCollect(view);
        return Levels(view);
    }

    /// <summary>
    /// Copies the collected objects of a view to another one, and returns their LOD levels.
    /// </summary>
    public int[] Copy(RenderView source, RenderView target)
    {
        AddToFrame(target);
        visibility.Copy(source, target);
        return Levels(target);
    }

    private void AddToFrame(RenderView view)
    {
        System.Views.Add(view);
        view.RenderStages.Add(opaque);
    }

    private static int[] Levels(RenderView view)
    {
        var levels = new List<int>();
        foreach (var renderObject in view.RenderObjects)
            levels.Add(((RenderMesh)renderObject).Mesh.LodLevel);
        return levels.Order().ToArray();
    }

    public void Dispose()
    {
        visibility.Dispose();
        System.Dispose();
    }
}
