// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Rendering;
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
        private readonly RenderView camera = new();

        public ModelComponent Component { get; }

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
            camera.View = Matrix.LookAtRH(new Vector3(0, 0, distance), Vector3.Zero, Vector3.UnitY);
            camera.Projection = Matrix.PerspectiveFovRH(fieldOfView, 1, 0.1f, 100) * Matrix.RotationZ(roll);
            camera.ViewProjection = camera.View * camera.Projection;
            camera.NearClipPlane = 0.1f;
            camera.FarClipPlane = 100;

            system.Views.Add(camera);
            camera.RenderStages.Add(opaque);
            visibility.TryCollect(camera);

            var levels = new List<int>();
            foreach (var renderObject in camera.RenderObjects)
                levels.Add(((RenderMesh)renderObject).Mesh.LodLevel);

            system.Reset();
            return levels.Order().ToArray();
        }

        public void Dispose()
        {
            visibility.Dispose();
            system.Dispose();
        }
    }
}
