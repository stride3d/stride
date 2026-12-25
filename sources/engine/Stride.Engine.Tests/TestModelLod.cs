// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Rendering;
using Stride.Rendering.Shadows;
using Xunit;
using System.Numerics;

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
    public void ViewCollectedEveryOtherFrameKeepsItsLevelWithinTheMargin()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.9f));
        scene.System.Reset();
        Assert.Equal(new[] { 0 }, scene.CollectLevels(2.1f));
    }

    [Fact]
    public void FrozenLevelHoldsAcrossASkippedFrame()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
        scene.System.FreezeLodLevels = true;
        scene.System.Reset();
        Assert.Equal(new[] { 1 }, scene.CollectLevels(1.5f));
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
    public void NegativeLodLevelIsRejected()
    {
        var mesh = new Mesh();

        Assert.Throws<ArgumentOutOfRangeException>(() => mesh.LodLevel = -1);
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
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
        var instance = model.Instantiate();
        // Instantiate does not copy the materials
        instance.Materials.AddRange(model.Materials);
        using var scene = new LodScene(instance);

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
        Assert.Empty(scene.CollectLevels(20.0f));
    }

    [Fact]
    public void InstantiatedModelHasItsOwnEntries()
    {
        var model = CreateModel();
        var instance = model.Instantiate();

        instance.Lods[0].ScreenSize = 0.9f;

        Assert.Equal(0.5f, model.Lods[0].ScreenSize);
    }

    [Fact]
    public void RotatedProjectionCollectsTheSameLevel()
    {
        using var scene = new LodScene(CreateModel());

        // Android rotates the projection to the orientation of the surface
        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.5f, roll: MathUtil.PiOverTwo));
    }

    [Theory]
    [InlineData(3.0f, 0)]
    [InlineData(6.0f, 1)]
    [InlineData(20.0f, 2)]
    public void OrthographicViewPicksTheLevelByItsHeight(float height, int level)
    {
        using var scene = new LodScene(CreateModel());

        // The Screen size is 2 / height at every distance. The quarter turn and the width which is twice the height tell the
        // rows of the projection apart from its columns.
        Assert.Equal(new[] { level }, scene.CollectOrthographicLevels(height));
        Assert.Equal(new[] { level }, scene.CollectOrthographicLevels(height, roll: MathUtil.PiOverTwo));
    }

    [Fact]
    public void RotatedWideProjectionCollectsTheSameLevel()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.5f, roll: MathUtil.PiOverTwo, aspectRatio: 2));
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
    public void ShadowViewOfACopiedViewCollectsTheLevelOfItsSource()
    {
        using var scene = new LodScene(CreateModel());
        var eye = new RenderView();
        var shadow = new ShadowMapRenderView { RenderView = eye };
        LodScene.Place(scene.Camera, 10.0f);
        LodScene.Place(eye, 1.5f);
        LodScene.Place(shadow, 1.5f);

        scene.Collect(scene.Camera);
        scene.Copy(scene.Camera, eye);

        Assert.Equal(new[] { 2 }, scene.Collect(shadow));
    }

    [Fact]
    public void ShadowViewOfACopiedViewRespectsTheCullSizeOfItsSource()
    {
        var model = CreateModel();
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
        using var scene = new LodScene(model);
        var eye = new RenderView();
        var shadow = new ShadowMapRenderView { RenderView = eye };
        LodScene.Place(scene.Camera, 20.0f);
        LodScene.Place(eye, 1.5f);
        LodScene.Place(shadow, 1.5f);

        scene.Collect(scene.Camera);
        scene.Copy(scene.Camera, eye);

        Assert.Empty(scene.Collect(shadow));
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
            Lods = { new ModelLod { ScreenSize = 0.1f } },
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

    [Fact]
    public void EntriesBeyondTheLastLevelAreIgnored()
    {
        using var scene = new LodScene(CreateModel(0.5f, 0.2f, 0.1f, 0.01f));

        Assert.Equal(new[] { 2 }, scene.CollectLevels(8.0f));
        Assert.Empty(scene.CollectLevels(20.0f));
    }

    [Fact]
    public void ZeroOnAMiddleLevelStopsThereAndNeverCulls()
    {
        using var scene = new LodScene(CreateModel(0.5f, 0, 0.1f));

        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.5f));
        Assert.Equal(new[] { 1 }, scene.CollectLevels(8.0f));
        Assert.Equal(new[] { 1 }, scene.CollectLevels(90.0f));
    }

    [Fact]
    public void ZeroOnTheLastLevelNeverCulls()
    {
        using var scene = new LodScene(CreateModel(0.5f, 0.2f, 0));

        Assert.Equal(new[] { 2 }, scene.CollectLevels(90.0f));
    }

    [Fact]
    public void FewerEntriesThanLevelsStopAtTheFirstMissingEntryAndNeverCull()
    {
        using var scene = new LodScene(CreateModel(0.5f));

        Assert.Equal(new[] { 1 }, scene.CollectLevels(8.0f));
        Assert.Equal(new[] { 1 }, scene.CollectLevels(90.0f));
    }

    [Fact]
    public void ModelWithoutEntriesAlwaysCollectsLevelZero()
    {
        using var scene = new LodScene(CreateModel(Array.Empty<float>()));

        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.5f));
        Assert.Equal(new[] { 0 }, scene.CollectLevels(90.0f));
    }

    [Theory]
    [InlineData(2.0f, 2)]
    [InlineData(1.0f, 1)]
    [InlineData(0.5f, 0)]
    public void LodScreenSizeScaleScalesTheThresholds(float scale, int level)
    {
        using var scene = new LodScene(CreateModel());
        scene.System.LodScreenSizeScale = scale;

        Assert.Equal(new[] { level }, scene.CollectLevels(3.0f));
    }

    [Fact]
    public void LodScreenSizeScaleScalesTheCullSize()
    {
        var model = CreateModel();
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
        using var scene = new LodScene(model);
        scene.System.LodScreenSizeScale = 3;

        // Screen size 0.2 is above the Cull size, but below three times the Cull size
        Assert.Empty(scene.CollectLevels(5.0f));
    }

    [Fact]
    public void ChangedLodScreenSizeScaleAppliesToTheNextFrame()
    {
        using var scene = new LodScene(CreateModel());

        Assert.Equal(new[] { 1 }, scene.CollectLevels(3.0f));
        scene.System.LodScreenSizeScale = 2;
        Assert.Equal(new[] { 2 }, scene.CollectLevels(3.0f));
        scene.System.LodScreenSizeScale = 0.5f;
        Assert.Equal(new[] { 0 }, scene.CollectLevels(3.0f));
    }

    [Fact]
    public void CullSizeHasTheMarginOfTheOtherThresholds()
    {
        var model = CreateModel();
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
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
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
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
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
        using var scene = new LodScene(model);
        scene.System.ForcedLodLevel = 0;

        Assert.Equal(new[] { 0 }, scene.CollectLevels(20.0f));
    }

    [Fact]
    public void TurningTheForcedLevelOffReturnsToNormalSelection()
    {
        var model = CreateModel();
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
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
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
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
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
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

    private static Model CreateModel() => CreateModel(0.5f, 0.2f);

    /// <summary>
    /// Creates a model with three levels, and one entry for each Screen size.
    /// </summary>
    private static Model CreateModel(params float[] screenSizes)
    {
        var model = new Model { Materials = { new Material { Passes = { new MaterialPass() } } } };
        foreach (var screenSize in screenSizes)
            model.Lods.Add(new ModelLod { ScreenSize = screenSize });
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

            var processor = new ModelRenderProcessor { VisibilityGroup = visibility };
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
        public int[] CollectLevels(float distance, float fieldOfView = WideFov, float roll = 0, float aspectRatio = 1)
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
        public static void Place(RenderView view, float distance, float fieldOfView = WideFov, float roll = 0, float aspectRatio = 1)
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
}
