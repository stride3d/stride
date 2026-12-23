// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Rendering;
using Stride.Rendering.Shadows;
using Xunit;

namespace Stride.Engine.Tests;

public class TestModelLod
{
    // Every mesh has a bounding sphere of radius 1 at the origin, so with a 90 degree field of view the Screen size is 1 / distance.
    private const float WideFov = MathUtil.PiOverTwo;

    [Theory]
    [InlineData(1.5f, 0)]
    [InlineData(3.0f, 1)]
    [InlineData(10.0f, 2)]
    public void EachLevelIsCollectedAtItsScreenSize(float distance, int level)
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { level }, scene.CollectLevels(distance));
    }

    [Fact]
    public void NarrowerFieldOfViewCollectsAFinerLevel()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
        Assert.Equal(new[] { 0 }, scene.CollectLevels(3.0f, MathUtil.DegreesToRadians(30)));
    }

    [Fact]
    public void LevelIsKeptWithinTheMarginAroundAThreshold()
    {
        using var scene = new LodScene(CreateModel());

        // The threshold between levels 0 and 1 is 0.5, so the margin spans Screen sizes 0.45 to 0.55
        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.9f));
        Assert.Equal(new[] { 0 }, scene.CollectLevels(2.1f));
        Assert.Equal(new[] { 1 }, scene.CollectLevels(2.3f));
        Assert.Equal(new[] { 1 }, scene.CollectLevels(1.9f));
        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.7f));
    }

    [Fact]
    public void ModelWithoutLevelsCollectsAllMeshes()
    {
        var model = new Model
        {
            Materials = { new Material { Passes = { new MaterialPass() } } },
            Meshes = { CreateMesh(0), CreateMesh(0) },
        };
        using var scene = new LodScene(model);

        Assert.Equal(new[] { 0, 0 }, scene.CollectLevels(10.0f));
    }

    [Fact]
    public void BoundsCoverAllLevels()
    {
        var model = CreateModel();
        model.Meshes[1].BoundingBox = new BoundingBox(-Vector3.One, new Vector3(3, 1, 1));
        using var scene = new LodScene(model);

        Assert.Equal(-Vector3.One, scene.Component.BoundingBox.Minimum);
        Assert.Equal(new Vector3(3, 1, 1), scene.Component.BoundingBox.Maximum);
    }

    [Fact]
    public void InstantiatedModelKeepsItsLevels()
    {
        var model = CreateModel();
        var instance = model.Instantiate();
        // Instantiate does not copy the materials
        instance.Materials.AddRange(model.Materials);
        using var scene = new LodScene(instance);

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
    }

    [Fact]
    public void RotatedProjectionCollectsTheSameLevel()
    {
        using var scene = new LodScene(CreateModel());

        // Android rotates the projection to the orientation of the surface
        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.5f, roll: MathUtil.PiOverTwo));
    }

    [Fact]
    public void ShadowViewCollectsTheLevelOfItsCameraView()
    {
        using var scene = new LodScene(CreateModel());
        var shadow = new ShadowMapRenderView { RenderView = scene.Camera };
        LodScene.Place(scene.Camera, 10.0f);
        LodScene.Place(shadow, 1.5f);

        Assert.Equal(new[] { 2 }, scene.Collect(scene.Camera));
        Assert.Equal(new[] { 2 }, scene.Collect(shadow));
    }

    [Fact]
    public void ShadowViewCollectedBeforeItsCameraViewCollectsTheSameLevel()
    {
        using var scene = new LodScene(CreateModel());
        var shadow = new ShadowMapRenderView { RenderView = scene.Camera };
        LodScene.Place(scene.Camera, 10.0f);
        LodScene.Place(shadow, 1.5f);

        Assert.Equal(new[] { 2 }, scene.Collect(shadow));
        Assert.Equal(new[] { 2 }, scene.Collect(scene.Camera));
    }

    [Fact]
    public void CopiedViewCollectsTheLevelOfItsSource()
    {
        using var scene = new LodScene(CreateModel());
        var eye = new RenderView();
        LodScene.Place(scene.Camera, 10.0f);
        LodScene.Place(eye, 1.5f);

        Assert.Equal(new[] { 2 }, scene.Collect(scene.Camera));
        Assert.Equal(new[] { 2 }, scene.Copy(scene.Camera, eye));
    }

    [Fact]
    public void SecondCameraWithAnotherFieldOfViewPicksItsOwnLevel()
    {
        using var scene = new LodScene(CreateModel());
        var other = new RenderView();
        LodScene.Place(scene.Camera, 3.0f);
        LodScene.Place(other, 3.0f, MathUtil.DegreesToRadians(30));

        Assert.Equal(new[] { 1 }, scene.Collect(scene.Camera));
        Assert.Equal(new[] { 0 }, scene.Collect(other));
    }

    private static Model CreateModel()
    {
        var model = new Model
        {
            Materials = { new Material { Passes = { new MaterialPass() } } },
            LodScreenSizes = { 0.5f, 0.2f },
        };
        for (int level = 0; level < 3; level++)
            model.Meshes.Add(CreateMesh(level));
        return model;
    }

    private static Mesh CreateMesh(int level)
    {
        return new Mesh
        {
            LodLevel = level,
            BoundingBox = new BoundingBox(-Vector3.One, Vector3.One),
            BoundingSphere = new BoundingSphere(Vector3.Zero, 1),
        };
    }

    private sealed class LodScene : IDisposable
    {
        private readonly RenderSystem system = new();
        private readonly VisibilityGroup visibility;
        private readonly RenderStage opaque = new("Opaque", "Main");
        private readonly ModelRenderProcessor processor;

        public ModelComponent Component { get; }

        public RenderView Camera { get; } = new();

        public LodScene(Model model)
        {
            visibility = new VisibilityGroup(system);
            system.RenderStages.Add(opaque);

            var feature = new MeshRenderFeature();
            feature.RenderStageSelectors.Add(new MeshTransparentRenderStageSelector
            {
                OpaqueRenderStage = opaque,
                EffectName = "Main",
            });
            system.RenderFeatures.Add(feature);

            processor = new ModelRenderProcessor { VisibilityGroup = visibility };
            Component = new ModelComponent(model);
            var entity = new Entity { Component };
            processor.ProcessEntityComponent(entity, Component, false);
            entity.Transform.UpdateWorldMatrix();
            Component.Update(entity.Transform);
            processor.Draw(null);
        }

        /// <summary>
        /// Collects one frame with the camera looking at the origin, and returns the LOD levels of the collected meshes.
        /// </summary>
        public int[] CollectLevels(float distance, float fieldOfView = WideFov, float roll = 0)
        {
            Place(Camera, distance, fieldOfView, roll);
            var levels = Collect(Camera);
            system.Reset();
            return levels;
        }

        /// <summary>
        /// Makes a view look at the origin.
        /// </summary>
        public static void Place(RenderView view, float distance, float fieldOfView = WideFov, float roll = 0)
        {
            view.View = Matrix.LookAtRH(new Vector3(0, 0, distance), Vector3.Zero, Vector3.UnitY);
            view.Projection = Matrix.PerspectiveFovRH(fieldOfView, 1, 0.1f, 100) * Matrix.RotationZ(roll);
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
            system.Views.Add(view);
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
            system.Dispose();
        }
    }
}
