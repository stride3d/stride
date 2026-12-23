// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Threading.Tasks;
using Stride.Core.Mathematics;
using Stride.Games;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Xunit;

namespace Stride.Engine.Tests;

/// <summary>
/// The LOD levels of an instanced model, picked for each instance from where the instancing processor puts it.
/// The camera is at the origin, looks along -Z and has a 45 degree field of view, so the Screen size of a unit cube
/// at distance d is 2.09 / d.
/// </summary>
public class TestModelLodInstancing : GameTestBase
{
    private readonly ModelTransformUsage usage;
    private readonly InstancingUserArray instancingArray;
    private ModelComponent modelComponent;
    private Entity entity;
    private SceneCameraRenderer cameraRenderer;
    private bool modelHasLevels = true;
    private Point[] pixelsToRead;
    private Color[] pixelColors;

    // One pixel in the middle of each quadrant of the back buffer: top left, top right, bottom left, bottom right
    private static readonly Point[] QuadrantCenters = [new(64, 64), new(192, 64), new(64, 192), new(192, 192)];

    public TestModelLodInstancing() : this(ModelTransformUsage.Ignore)
    {
    }

    private TestModelLodInstancing(ModelTransformUsage usage)
    {
        this.usage = usage;
        instancingArray = new InstancingUserArray { ModelTransformUsage = usage };
        GraphicsDeviceManager.PreferredBackBufferWidth = 256;
        GraphicsDeviceManager.PreferredBackBufferHeight = 256;
        // Instancing buffers are structured buffers
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_10_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_10_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var camera = new CameraComponent();
        var compositor = GraphicsCompositorHelper.CreateDefault(enablePostEffects: false, camera: camera, clearColor: Color4.Black);
        compositor.RenderFeatures.OfType<MeshRenderFeature>().Single().RenderFeatures.Add(new InstancingRenderFeature());
        cameraRenderer = (SceneCameraRenderer)compositor.Game;

        var scene = new Scene();
        scene.Entities.Add(new Entity { camera });

        var model = new CubeProceduralModel().Generate(Services);
        model.Materials.Add(CreateEmissiveMaterial(new Color4(1, 0, 0, 1)));
        if (modelHasLevels)
        {
            // Each level has its own colour
            model.Materials.Add(CreateEmissiveMaterial(new Color4(0, 1, 0, 1)));
            model.Materials.Add(CreateEmissiveMaterial(new Color4(0, 0, 1, 1)));
            model.Meshes.Add(new Mesh(model.Meshes[0]) { LodLevel = 1, MaterialIndex = 1 });
            model.Meshes.Add(new Mesh(model.Meshes[0]) { LodLevel = 2, MaterialIndex = 2 });
            model.LodScreenSizes.Add(0.5f);
            model.LodScreenSizes.Add(0.2f);
            model.CullScreenSize = 0.05f;
        }
        modelComponent = new ModelComponent { Model = model };

        entity = new Entity { modelComponent, new InstancingComponent { Type = instancingArray } };
        // With Ignore, the entity is far away and only the instances matter. With the others, the half turn tells the
        // order of the two matrices apart.
        if (usage == ModelTransformUsage.Ignore)
        {
            entity.Transform.Position = new Vector3(0, 0, -100);
        }
        else
        {
            entity.Transform.Position = new Vector3(0, 0, -1);
            entity.Transform.Rotation = Quaternion.RotationY(MathUtil.Pi);
        }
        scene.Entities.Add(entity);

        SceneSystem.SceneInstance = new SceneInstance(Services, scene);
        SceneSystem.GraphicsCompositor = compositor;
    }

    private MaterialInstance CreateEmissiveMaterial(Color4 color)
    {
        return Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes = { Emissive = new MaterialEmissiveMapFeature(new ComputeColor(color)) },
        });
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);

        if (pixelsToRead != null)
        {
            var pixels = GraphicsDevice.Presenter.BackBuffer.GetData<Color>(GraphicsContext.CommandList);
            var width = GraphicsDevice.Presenter.BackBuffer.Width;
            pixelColors = pixelsToRead.Select(point => pixels[point.Y * width + point.X]).ToArray();
            pixelsToRead = null;
        }
    }

    private async Task<Color[]> ReadPixels(params Point[] points)
    {
        pixelColors = null;
        pixelsToRead = points;
        while (pixelColors == null)
            await Script.NextFrame();
        return pixelColors;
    }

    /// <summary>
    /// The instance matrix which puts a cube of the given scale with its centre at the given position.
    /// </summary>
    private Matrix InstanceAt(Vector3 position, float scale = 1)
    {
        // With the others than Ignore, the entity is half a turn around Y and one unit ahead of the camera
        var translation = usage switch
        {
            ModelTransformUsage.PreMultiply => new Vector3(position.X, position.Y, position.Z + scale),
            ModelTransformUsage.PostMultiply => new Vector3(-position.X, position.Y, -position.Z - 1),
            _ => position,
        };
        return Matrix.Scaling(scale) * Matrix.Translation(translation);
    }

    /// <summary>
    /// The instance matrix which puts a cube of the given scale at the given distance in front of the camera.
    /// </summary>
    private Matrix InstanceAt(float distance, float scale = 1)
    {
        return InstanceAt(new Vector3(0, 0, -distance), scale);
    }

    /// <summary>
    /// Four instances, one in each quadrant of the screen, at distances 2.5, 7, 20 and 60.
    /// </summary>
    private void SetInstancesInQuadrants()
    {
        instancingArray.UpdateWorldMatrices(
        [
            InstanceAt(new Vector3(-0.497f, 0.497f, -2.399f)),
            InstanceAt(new Vector3(1.391f, 1.391f, -6.718f)),
            InstanceAt(new Vector3(-3.975f, -3.975f, -19.19f)),
            InstanceAt(new Vector3(11.93f, -11.93f, -57.58f)),
        ]);
    }

    private void SetInstances(params float[] distances)
    {
        instancingArray.UpdateWorldMatrices(distances.Select(distance => InstanceAt(distance)).ToArray());
    }

    private RenderModel RenderModel => SceneSystem.SceneInstance.Processors.OfType<ModelRenderProcessor>().Single().RenderModels[modelComponent];

    private int[] InstanceCounts()
    {
        var instancing = RenderModel.Instancing;
        var view = cameraRenderer.RenderView;
        return [instancing.GetInstanceCount(view, 0), instancing.GetInstanceCount(view, 1), instancing.GetInstanceCount(view, 2)];
    }

    private async Task WaitFrames()
    {
        for (int i = 0; i < 3; i++)
            await Script.NextFrame();
    }

    private static void Run(TestModelLodInstancing game, Func<Task> script)
    {
        Exception failure = null;
        bool completed = false;
        game.Script.AddTask(async () =>
        {
            game.ScreenShotAutomationEnabled = false;
            try
            {
                await script();
                completed = true;
            }
            catch (Exception e)
            {
                failure = e;
            }
            game.Exit();
        });
        RunGameTest(game);

        Assert.Null(failure);
        Assert.True(completed);
    }

    [Theory]
    [InlineData(ModelTransformUsage.Ignore)]
    [InlineData(ModelTransformUsage.PreMultiply)]
    [InlineData(ModelTransformUsage.PostMultiply)]
    public void EachInstancePicksTheLevelOfWhereItIsDrawn(ModelTransformUsage usage)
    {
        var game = new TestModelLodInstancing(usage);
        Run(game, async () =>
        {
            // The third cube is twice as large, so it has the Screen size of one at half its distance
            game.instancingArray.UpdateWorldMatrices([game.InstanceAt(2.5f), game.InstanceAt(7), game.InstanceAt(14, 2), game.InstanceAt(20), game.InstanceAt(60)]);
            await game.WaitFrames();

            var levels = game.RenderModel.Instancing.GetViewInstances(game.cameraRenderer.RenderView).Levels;
            Assert.Equal(new[] { 0, 1, 1, 2, -1 }, levels);
            Assert.Equal(new[] { 1, 2, 1 }, game.InstanceCounts());
        });
    }

    [Theory]
    [InlineData(ModelTransformUsage.Ignore)]
    [InlineData(ModelTransformUsage.PreMultiply)]
    [InlineData(ModelTransformUsage.PostMultiply)]
    public void EachLevelIsDrawnWithTheInstancesThatPickedIt(ModelTransformUsage usage)
    {
        var game = new TestModelLodInstancing(usage);
        Run(game, async () =>
        {
            game.SetInstancesInQuadrants();
            await game.WaitFrames();

            var colors = await game.ReadPixels(QuadrantCenters);
            Assert.Equal(new[] { Color.Red, new Color(0, 255, 0), Color.Blue, Color.Black }, colors);
            Assert.Equal(new[] { 1, 1, 1 }, game.InstanceCounts());
        });
    }

    [Fact]
    public void TheInstancesOfOneLevelAreDrawnInOneBatch()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.instancingArray.UpdateWorldMatrices(
            [
                game.InstanceAt(new Vector3(-0.497f, 0.497f, -2.399f)),
                game.InstanceAt(new Vector3(0.497f, 0.497f, -2.399f)),
            ]);
            await game.WaitFrames();

            var colors = await game.ReadPixels(QuadrantCenters[0], QuadrantCenters[1]);
            Assert.Equal(new[] { Color.Red, Color.Red }, colors);
            Assert.Equal(new[] { 2, 0, 0 }, game.InstanceCounts());
        });
    }

    [Fact]
    public void AModelWithoutLevelsDrawsAllItsInstances()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore) { modelHasLevels = false };
        Run(game, async () =>
        {
            game.SetInstancesInQuadrants();
            await game.WaitFrames();

            var colors = await game.ReadPixels(QuadrantCenters);
            Assert.Equal(new[] { Color.Red, Color.Red, Color.Red, Color.Red }, colors);
        });
    }

    [Fact]
    public void TheInstanceCountCanChangeBetweenFrames()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(2.5f, 7);
            await game.WaitFrames();
            Assert.Equal(new[] { 1, 1, 0 }, game.InstanceCounts());

            game.SetInstances(2.5f, 2.5f, 7, 20, 20);
            await game.WaitFrames();
            Assert.Equal(new[] { 2, 1, 2 }, game.InstanceCounts());

            game.SetInstances(20);
            await game.WaitFrames();
            Assert.Equal(new[] { 0, 0, 1 }, game.InstanceCounts());

            // A view picks levels for a disabled model component too
            game.modelComponent.Enabled = false;
            game.SetInstances(2.5f, 2.5f, 2.5f, 2.5f, 2.5f, 2.5f, 2.5f);
            await game.WaitFrames();

            game.modelComponent.Enabled = true;
            await game.WaitFrames();
            Assert.Equal(new[] { 7, 0, 0 }, game.InstanceCounts());
        });
    }

    [Fact]
    public void ARemovedInstancingComponentLeavesTheRenderModel()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(2.5f);
            await game.WaitFrames();
            var instancing = game.RenderModel.Instancing;
            var buffer = instancing.GetViewInstances(game.cameraRenderer.RenderView).WorldBuffers[0];
            Assert.False(buffer.IsDisposed);

            game.entity.Remove<InstancingComponent>();
            await game.WaitFrames();
            Assert.Null(game.RenderModel.Instancing);
            Assert.Empty(instancing.Views);
            Assert.True(buffer.IsDisposed);
        });
    }

    [Fact]
    public void AViewWhichIsNoLongerDrawnReleasesItsBuffers()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(2.5f);
            await game.WaitFrames();
            var instancing = game.RenderModel.Instancing;
            var oldView = game.cameraRenderer.RenderView;
            var buffer = instancing.GetViewInstances(oldView).WorldBuffers[0];

            // Another camera renderer draws the same scene with its own view
            var renderer = new SceneCameraRenderer { Camera = game.cameraRenderer.Camera, Child = game.cameraRenderer.Child };
            game.SceneSystem.GraphicsCompositor.Game = renderer;
            await game.WaitFrames();

            Assert.Equal(renderer.RenderView, Assert.Single(instancing.Views).View);
            Assert.True(buffer.IsDisposed);
        });
    }
}
