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
        model.CullScreenSize = 0.1f;
        var instance = model.Instantiate();
        // Instantiate does not copy the materials
        instance.Materials.AddRange(model.Materials);
        using var scene = new LodScene(instance);

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
        Assert.Empty(scene.CollectLevels(20.0f));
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

    [Fact]
    public void ModelBelowItsCullSizeIsNotCollected()
    {
        var model = new Model
        {
            Materials = { new Material { Passes = { new MaterialPass() } } },
            Meshes = { CreateMesh(0) },
            CullScreenSize = 0.1f,
        };
        using var scene = new LodScene(model);

        Assert.Equal(new[] { 0 }, scene.CollectLevels(5.0f));
        Assert.Empty(scene.CollectLevels(20.0f));
    }

    [Fact]
    public void ModelWithoutCullSizeIsAlwaysCollected()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 2 }, scene.CollectLevels(90.0f));
    }

    [Theory]
    [InlineData(2.0f, 2)]
    [InlineData(1.0f, 1)]
    [InlineData(0.5f, 0)]
    public void LodBiasScalesTheThresholds(float bias, int level)
    {
        using var scene = new LodScene(CreateModel());
        scene.System.LodBias = bias;

        Assert.Equal(new[] { level }, scene.CollectLevels(3.0f));
    }

    [Fact]
    public void LodBiasScalesTheCullSize()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.1f;
        using var scene = new LodScene(model);
        scene.System.LodBias = 3;

        // Screen size 0.2 is above the Cull size, but below three times the Cull size
        Assert.Empty(scene.CollectLevels(5.0f));
    }

    [Fact]
    public void ChangedLodBiasAppliesToTheNextFrame()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
        scene.System.LodBias = 2;
        Assert.Equal(new[] { 2 }, scene.CollectLevels(3.0f));
        scene.System.LodBias = 0.5f;
        Assert.Equal(new[] { 0 }, scene.CollectLevels(3.0f));
    }

    [Fact]
    public void CullSizeHasTheMarginOfTheOtherThresholds()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.1f;
        using var scene = new LodScene(model);

        // The margin spans Screen sizes 0.09 to 0.11
        Assert.Equal(new[] { 2 }, scene.CollectLevels(9.0f));
        Assert.Equal(new[] { 2 }, scene.CollectLevels(10.5f));
        Assert.Empty(scene.CollectLevels(12.0f));
        Assert.Empty(scene.CollectLevels(9.5f));
        Assert.Equal(new[] { 2 }, scene.CollectLevels(8.0f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShadowViewOfACameraViewWhichCulledTheModelCollectsNothing(bool shadowFirst)
    {
        var model = CreateModel();
        model.CullScreenSize = 0.1f;
        using var scene = new LodScene(model);
        var shadow = new ShadowMapRenderView { RenderView = scene.Camera };
        LodScene.Place(scene.Camera, 20.0f);
        LodScene.Place(shadow, 1.5f);

        Assert.Empty(scene.Collect(shadowFirst ? shadow : scene.Camera));
        Assert.Empty(scene.Collect(shadowFirst ? scene.Camera : shadow));
    }

    [Theory]
    [InlineData(1.5f)]
    [InlineData(10.0f)]
    public void ForcedLevelIsCollectedWhateverTheScreenSize(float distance)
    {
        using var scene = new LodScene(CreateModel());
        scene.System.ForcedLodLevel = 1;

        Assert.Equal(new[] { 1 }, scene.CollectLevels(distance));
    }

    [Fact]
    public void ForcedLevelAboveTheLastLevelCollectsTheLastLevel()
    {
        using var scene = new LodScene(CreateModel());
        scene.System.ForcedLodLevel = 5;

        Assert.Equal(new[] { 2 }, scene.CollectLevels(1.5f));
    }

    [Fact]
    public void ForcedLevelOverridesTheCullSize()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.1f;
        using var scene = new LodScene(model);
        scene.System.ForcedLodLevel = 0;

        Assert.Equal(new[] { 0 }, scene.CollectLevels(20.0f));
    }

    [Fact]
    public void TurningTheForcedLevelOffReturnsToNormalSelection()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.1f;
        using var scene = new LodScene(model);

        scene.System.ForcedLodLevel = 2;
        Assert.Equal(new[] { 2 }, scene.CollectLevels(1.5f));
        scene.System.ForcedLodLevel = null;
        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.5f));

        scene.System.ForcedLodLevel = 0;
        Assert.Equal(new[] { 0 }, scene.CollectLevels(20.0f));
        scene.System.ForcedLodLevel = null;
        Assert.Empty(scene.CollectLevels(20.0f));
    }

    [Fact]
    public void FrozenLevelsStayWhileTheCameraMoves()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.1f;
        using var scene = new LodScene(model);

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
        scene.System.FreezeLodLevels = true;
        Assert.Equal(new[] { 1 }, scene.CollectLevels(1.5f));
        Assert.Equal(new[] { 1 }, scene.CollectLevels(8.0f));
        Assert.Equal(new[] { 1 }, scene.CollectLevels(20.0f));
        Assert.Equal(new[] { 1 }, scene.CollectLevels(1.5f));
    }

    [Fact]
    public void FrozenModelStaysCulled()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.1f;
        using var scene = new LodScene(model);

        // Without a level to keep, the first frame picks one
        scene.System.FreezeLodLevels = true;
        Assert.Empty(scene.CollectLevels(20.0f));
        Assert.Empty(scene.CollectLevels(1.5f));
        Assert.Empty(scene.CollectLevels(1.5f));
    }

    [Fact]
    public void TurningFreezeOffReturnsToNormalSelection()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 2 }, scene.CollectLevels(10.0f));
        scene.System.FreezeLodLevels = true;
        Assert.Equal(new[] { 2 }, scene.CollectLevels(1.5f));
        scene.System.FreezeLodLevels = false;
        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.5f));
    }

    [Fact]
    public void ForcedLevelHasPriorityOverFrozenLevels()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
        scene.System.FreezeLodLevels = true;
        scene.System.ForcedLodLevel = 2;
        Assert.Equal(new[] { 2 }, scene.CollectLevels(3.0f));
    }

    [Fact]
    public void EachInstancePicksItsOwnLevel()
    {
        using var scene = new LodScene(CreateModel());
        scene.SetInstances(3, 8, 30, 30);

        Assert.Equal(new[] { 0, 1, 2 }, scene.CollectInstanceLevels());
        Assert.Equal(new[] { 1, 1, 2 }, scene.InstanceCounts(scene.Camera));
    }

    [Fact]
    public void LevelWithoutInstancesIsNotCollected()
    {
        using var scene = new LodScene(CreateModel());
        scene.SetInstances(3, 3, 3, 3);

        Assert.Equal(new[] { 0 }, scene.CollectInstanceLevels());
        Assert.Equal(new[] { 4, 0, 0 }, scene.InstanceCounts(scene.Camera));
    }

    [Fact]
    public void InstanceBelowTheCullSizeIsNotCounted()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.05f;
        using var scene = new LodScene(model);
        scene.SetInstances(3, 100);

        Assert.Equal(new[] { 0 }, scene.CollectInstanceLevels());
        Assert.Equal(new[] { 1, 0, 0 }, scene.InstanceCounts(scene.Camera));

        scene.MoveInstance(0, 100);
        Assert.Empty(scene.CollectInstanceLevels());
    }

    [Fact]
    public void InstanceKeepsItsLevelWithinTheMarginAroundAThreshold()
    {
        using var scene = new LodScene(CreateModel());

        // The margin spans Screen sizes 0.45 to 0.55, and the distances give 0.60, 0.47 and 0.40
        scene.SetInstances(4);
        Assert.Equal(new[] { 0 }, scene.CollectInstanceLevels());
        scene.MoveInstance(0, 5.1f);
        Assert.Equal(new[] { 0 }, scene.CollectInstanceLevels());
        scene.MoveInstance(0, 6);
        Assert.Equal(new[] { 1 }, scene.CollectInstanceLevels());
    }

    [Fact]
    public void EachCameraPicksTheLevelsOfTheInstancesForItself()
    {
        using var scene = new LodScene(CreateModel());
        scene.SetInstances(3, 11);
        var other = new RenderView();
        LodScene.PlaceAt(scene.Camera, 0, -1);
        // Looks back from behind the second instance
        LodScene.PlaceAt(other, -14, 1);

        scene.Collect(scene.Camera);
        scene.Collect(other);

        // The other camera is 11 from the first instance and 3 from the second one
        Assert.Equal(new[] { 0, 1 }, scene.RenderModel.Instancing.GetViewInstances(scene.Camera).Levels);
        Assert.Equal(new[] { 1, 0 }, scene.RenderModel.Instancing.GetViewInstances(other).Levels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShadowViewCollectsTheInstanceLevelsOfItsCameraView(bool shadowFirst)
    {
        using var scene = new LodScene(CreateModel());
        scene.SetInstances(8, 30);
        var shadow = new ShadowMapRenderView { RenderView = scene.Camera };
        LodScene.PlaceAt(scene.Camera, 0, -1);
        // Near the second instance
        LodScene.PlaceAt(shadow, -33, 1);

        Assert.Equal(new[] { 1, 2 }, scene.Collect(shadowFirst ? shadow : scene.Camera));
        Assert.Equal(new[] { 1, 2 }, scene.Collect(shadowFirst ? scene.Camera : shadow));
        Assert.Null(scene.RenderModel.Instancing.GetViewInstances(shadow));
    }

    [Fact]
    public void ForcedLevelAppliesToAllInstances()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.05f;
        using var scene = new LodScene(model);
        scene.System.ForcedLodLevel = 2;
        scene.SetInstances(3, 8, 100);

        Assert.Equal(new[] { 2 }, scene.CollectInstanceLevels());
        Assert.Equal(new[] { 0, 0, 3 }, scene.InstanceCounts(scene.Camera));
    }

    [Fact]
    public void FrozenInstancesKeepTheirLevels()
    {
        using var scene = new LodScene(CreateModel());
        scene.SetInstances(8);

        Assert.Equal(new[] { 1 }, scene.CollectInstanceLevels());
        scene.System.FreezeLodLevels = true;
        scene.MoveInstance(0, 3);
        Assert.Equal(new[] { 1 }, scene.CollectInstanceLevels());
    }

    [Fact]
    public void InstancesInUserBuffersAreDrawnAtLevelZeroAndNeverCulled()
    {
        var model = CreateModel();
        model.CullScreenSize = 0.05f;
        using var scene = new LodScene(model);
        scene.RenderModel.Instancing = new RenderInstancing { InstanceCount = 4, BuffersManagedByUser = true };

        // The model itself is far below its Cull size
        Assert.Equal(new[] { 0 }, scene.CollectLevels(90.0f));
    }

    [Fact]
    public void InstancedModelWithoutLevelsCollectsAllMeshes()
    {
        var model = new Model
        {
            Materials = { new Material { Passes = { new MaterialPass() } } },
            Meshes = { CreateMesh(0), CreateMesh(0) },
        };
        using var scene = new LodScene(model);
        scene.SetInstances(3, 30);

        Assert.Equal(new[] { 0, 0 }, scene.CollectInstanceLevels());
        Assert.Empty(scene.RenderModel.Instancing.Views);
    }

    [Fact]
    public void CopiedViewDrawsTheInstanceLevelsOfItsSource()
    {
        using var scene = new LodScene(CreateModel());
        scene.SetInstances(8);
        var eye = new RenderView();
        LodScene.PlaceAt(scene.Camera, 0, -1);
        LodScene.PlaceAt(eye, -5, -1);

        scene.Collect(scene.Camera);
        Assert.Equal(new[] { 1 }, scene.Copy(scene.Camera, eye));
        Assert.Same(scene.Camera, eye.LodView);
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
        private readonly VisibilityGroup visibility;
        private readonly RenderStage opaque = new("Opaque", "Main");
        private readonly ModelRenderProcessor processor;

        public ModelComponent Component { get; }

        public RenderView Camera { get; } = new();

        public RenderSystem System { get; } = new();

        public LodScene(Model model)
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
            System.Reset();
            return levels;
        }

        public RenderModel RenderModel => processor.RenderModels[Component];

        /// <summary>
        /// Instances the model, with a sphere of radius 1 for each instance at the given distance from the origin along -Z.
        /// </summary>
        public void SetInstances(params float[] distances)
        {
            RenderModel.Instancing = new RenderInstancing
            {
                InstanceCount = distances.Length,
                InstanceSpheres = new BoundingSphere[distances.Length],
            };
            for (int i = 0; i < distances.Length; i++)
                MoveInstance(i, distances[i]);
        }

        public void MoveInstance(int index, float distance)
        {
            RenderModel.Instancing.InstanceSpheres[index] = new BoundingSphere(new Vector3(0, 0, -distance), 1);
        }

        /// <summary>
        /// Collects one frame with a 45 degree camera at the origin, so that the Screen size of an instance is 2.4142 / distance.
        /// </summary>
        public int[] CollectInstanceLevels()
        {
            PlaceAt(Camera, 0, -1);
            var levels = Collect(Camera);
            System.Reset();
            return levels;
        }

        public int[] InstanceCounts(RenderView view)
        {
            var counts = new int[RenderModel.LodLevelCount];
            for (int level = 0; level < counts.Length; level++)
                counts[level] = RenderModel.Instancing.GetInstanceCount(view, level);
            return counts;
        }

        /// <summary>
        /// Puts a 45 degree view on the Z axis, looking along it.
        /// </summary>
        public static void PlaceAt(RenderView view, float z, float direction)
        {
            var position = new Vector3(0, 0, z);
            view.View = Matrix.LookAtRH(position, position + new Vector3(0, 0, direction), Vector3.UnitY);
            view.Projection = Matrix.PerspectiveFovRH(MathUtil.PiOverFour, 1, 0.1f, 100);
            view.ViewProjection = view.View * view.Projection;
            view.NearClipPlane = 0.1f;
            view.FarClipPlane = 100;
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
}
