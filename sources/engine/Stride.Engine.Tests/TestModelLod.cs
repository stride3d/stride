// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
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
    public void InstantiatedModelKeepsItsBoundingSphere()
    {
        var model = CreateModel();
        model.BoundingSphere = new BoundingSphere(Vector3.UnitY, 2);

        Assert.Equal(model.BoundingSphere, model.Instantiate().BoundingSphere);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkinnedModelPicksTheSameLevelInEveryPose(bool hasBoundingSphere)
    {
        var model = CreateSkinnedModel();
        if (!hasBoundingSphere)
            model.BoundingSphere = default;
        using var scene = new LodScene(model);

        // The component sphere has a radius of 1, then of 3
        Assert.Equal(new[] { 1 }, scene.CollectLevels(4.0f));
        SpreadNodes(scene, 2);
        Assert.Equal(new[] { 1 }, scene.CollectLevels(4.0f));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ModelWithMeshesOnAnimatedNodesPicksTheSameLevelInEveryPose(bool hasBoundingSphere)
    {
        var model = CreateModelOnTwoNodes();
        if (!hasBoundingSphere)
            model.BoundingSphere = default;
        using var scene = new LodScene(model);

        // The component sphere has a radius of 1, then of 3
        Assert.Equal(new[] { 1, 1 }, scene.CollectLevels(4.0f));
        SpreadNodes(scene, 2);
        Assert.Equal(new[] { 1, 1 }, scene.CollectLevels(4.0f));
    }

    [Fact]
    public void LargerEntityCollectsAFinerLevel()
    {
        using var scene = new LodScene();
        scene.Add(CreateSkinnedModel(), scale: 2);
        scene.Update();

        // The radius is 1 in the model and 2 in the world
        Assert.Equal(new[] { 1 }, scene.CollectLevels(6.0f));
    }

    [Fact]
    public void AnimationWhichMovesTheModelAwayCollectsACoarserLevel()
    {
        using var scene = new LodScene(CreateSkinnedModel());

        Assert.Equal(new[] { 1 }, scene.CollectLevels(4.0f));
        var nodes = scene.Component.Skeleton.NodeTransformations;
        nodes[1].Transform.Position = nodes[2].Transform.Position = new Vector3(0, 0, -4);
        scene.Update();

        Assert.Equal(new[] { 2 }, scene.CollectLevels(4.0f));
    }

    [Theory]
    [InlineData(1, 1.5f, 0)]
    [InlineData(1, 4.0f, 1)]
    [InlineData(1, 8.0f, 2)]
    // The second mesh is 3 times as large, so the two spheres have a radius of 3
    [InlineData(3, 4.0f, 0)]
    [InlineData(3, 8.0f, 1)]
    public void ModelWithoutBoundingSpherePicksTheLevelsOfItsMeshesOnTheirNodes(float nodeScale, float distance, int level)
    {
        foreach (var hasBoundingSphere in new[] { true, false })
        {
            var model = CreateModelOnTwoNodes();
            model.Skeleton.Nodes[2].Transform.Scale = new Vector3(nodeScale);
            model.BoundingSphere = hasBoundingSphere ? new BoundingSphere(Vector3.Zero, nodeScale) : default;
            using var scene = new LodScene(model);

            Assert.Equal(new[] { level, level }, scene.CollectLevels(distance));
        }
    }

    [Fact]
    public void ModelWithoutBoundingSphereFollowsAChangeOfItsMeshes()
    {
        var model = CreateModel();
        using var scene = new LodScene(model);
        Assert.Equal(new[] { 1 }, scene.CollectLevels(4.0f));

        foreach (var mesh in model.Meshes)
            mesh.BoundingSphere = new BoundingSphere(Vector3.Zero, 3);
        scene.Update();

        Assert.Equal(new[] { 0 }, scene.CollectLevels(4.0f));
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

    [Theory]
    [InlineData(2.0f, 0)]
    [InlineData(4.0f, 1)]
    [InlineData(12.0f, 2)]
    public void MeshesWithoutBoundingSpherePickTheLevelsOfTheirBoundingBoxes(float distance, int level)
    {
        var model = CreateModel();
        foreach (var mesh in model.Meshes)
            mesh.BoundingSphere = default;
        using var scene = new LodScene(model);

        // The sphere around the box has a radius of 1.73
        Assert.Equal(new[] { level }, scene.CollectLevels(distance));
    }

    [Fact]
    public void BoundingBoxAwayFromTheOriginGivesTheDistance()
    {
        var model = CreateModel();
        MoveBoundsToBoundingBoxes(model, new Vector3(0, 0, 17));
        using var scene = new LodScene(model);

        // The box is 3 from the camera, and its node is 20 from it
        Assert.Equal(new[] { 0 }, scene.CollectLevels(20.0f));
    }

    [Fact]
    public void BoundingBoxOfASkinnedMeshAwayFromTheOriginGivesTheDistance()
    {
        var model = CreateSkinnedModel();
        MoveBoundsToBoundingBoxes(model, new Vector3(0, 0, 17));
        using var scene = new LodScene(model);

        // The box is 3 from the camera, and its bones are 20 from it. The sphere of the model has a radius of 1.
        Assert.Equal(new[] { 1 }, scene.CollectLevels(20.0f));
    }

    [Fact]
    public void RenderModelWithoutAModelCollectsItsMeshes()
    {
        using var scene = new LodScene();
        var renderMesh = new RenderMesh
        {
            Enabled = true,
            Mesh = CreateMesh(0),
            MaterialPass = new MaterialPass(),
            RenderModel = new RenderModel(),
        };
        renderMesh.RenderModel.Meshes = [renderMesh];
        scene.Add(renderMesh);

        Assert.Equal(new[] { 0 }, scene.CollectLevels(3.0f));
    }

    [Fact]
    public void ModelWithoutBoundsDrawsLevelZeroAndIsNeverCulled()
    {
        using var scene = new LodScene(CreateModelWithoutBounds());

        Assert.Equal(new[] { 0 }, scene.CollectLevels(20.0f));
    }

    [Fact]
    public void ModelWithoutBoundsCollectsTheForcedLevel()
    {
        using var scene = new LodScene(CreateModelWithoutBounds());
        scene.System.ForcedLodLevel = 2;

        Assert.Equal(new[] { 2 }, scene.CollectLevels(20.0f));
    }

    [Fact]
    public void FrozenLevelIsLimitedToTheLevelsOfTheModel()
    {
        var model = CreateModel();
        using var scene = new LodScene(model);
        Assert.Equal(new[] { 2 }, scene.CollectLevels(10.0f));
        scene.System.FreezeLodLevels = true;

        model.Meshes.RemoveAt(2);
        scene.Update();

        Assert.Equal(new[] { 1 }, scene.CollectLevels(10.0f));
    }

    [Fact]
    public void AnotherModelDoesNotKeepTheFrozenCull()
    {
        var model = CreateModel();
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
        using var scene = new LodScene(model);
        Assert.Empty(scene.CollectLevels(20.0f));
        scene.System.FreezeLodLevels = true;

        scene.Component.Model = CreateModel();
        scene.Update();

        Assert.Equal(new[] { 0 }, scene.CollectLevels(1.5f));
    }

    /// <summary>
    /// Leaves each mesh with only a bounding box, around a center away from its node.
    /// </summary>
    private static void MoveBoundsToBoundingBoxes(Model model, Vector3 center)
    {
        foreach (var mesh in model.Meshes)
        {
            mesh.BoundingSphere = default;
            mesh.BoundingBox = new BoundingBox(center - Vector3.One, center + Vector3.One);
        }
    }

    private static Model CreateModelWithoutBounds()
    {
        var model = CreateModel();
        model.Lods.Add(new ModelLod { ScreenSize = 0.1f });
        foreach (var mesh in model.Meshes)
        {
            mesh.BoundingSphere = default;
            mesh.BoundingBox = default;
        }
        return model;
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

    /// <summary>
    /// A model with three levels, skinned to two bones which are both at the origin in the default pose.
    /// </summary>
    private static Model CreateSkinnedModel()
    {
        var model = CreateModel();
        model.Skeleton = CreateSkeleton();
        model.BoundingSphere = new BoundingSphere(Vector3.Zero, 1);
        var bones = new[]
        {
            new MeshBoneDefinition { NodeIndex = 1, LinkToMeshMatrix = Matrix4x4.Identity },
            new MeshBoneDefinition { NodeIndex = 2, LinkToMeshMatrix = Matrix4x4.Identity },
        };
        foreach (var mesh in model.Meshes)
            mesh.Skinning = new MeshSkinningDefinition { Bones = bones };
        return model;
    }

    /// <summary>
    /// A model with each level once on each of two nodes, which are both at the origin in the default pose.
    /// </summary>
    private static Model CreateModelOnTwoNodes()
    {
        var model = CreateModel();
        model.Skeleton = CreateSkeleton();
        model.BoundingSphere = new BoundingSphere(Vector3.Zero, 1);
        foreach (var mesh in model.Meshes.ToArray())
        {
            mesh.NodeIndex = 1;
            var other = new Mesh(mesh) { NodeIndex = 2 };
            model.Meshes.Add(other);
        }
        return model;
    }

    /// <summary>
    /// A root with two children at its origin.
    /// </summary>
    private static Skeleton CreateSkeleton()
    {
        return new Skeleton { Nodes = [CreateNode(-1), CreateNode(0), CreateNode(0)] };
    }

    private static ModelNodeDefinition CreateNode(int parentIndex)
    {
        return new ModelNodeDefinition
        {
            ParentIndex = parentIndex,
            Transform = new TransformTRS { Rotation = Quaternion.Identity, Scale = Vector3.One },
            Flags = ModelNodeFlags.Default,
        };
    }

    /// <summary>
    /// Moves the two children of the root apart, which leaves the middle of the model where it is.
    /// </summary>
    private static void SpreadNodes(LodScene scene, float distance)
    {
        var nodes = scene.Component.Skeleton.NodeTransformations;
        nodes[1].Transform.Position = new Vector3(-distance, 0, 0);
        nodes[2].Transform.Position = new Vector3(distance, 0, 0);
        scene.Update();
    }

    internal static Mesh CreateMesh(int level)
    {
        return new Mesh
        {
            LodLevel = level,
            BoundingBox = new BoundingBox(-Vector3.One, Vector3.One),
            BoundingSphere = new BoundingSphere(Vector3.Zero, 1),
        };
    }
}
