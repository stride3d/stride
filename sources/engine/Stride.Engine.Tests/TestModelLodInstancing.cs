// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Threading.Tasks;
using Stride.Core.Mathematics;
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

    public TestModelLodInstancing() : this(ModelTransformUsage.Ignore)
    {
    }

    private TestModelLodInstancing(ModelTransformUsage usage)
    {
        this.usage = usage;
        instancingArray = new InstancingUserArray { ModelTransformUsage = usage };
        GraphicsDeviceManager.PreferredBackBufferWidth = 64;
        GraphicsDeviceManager.PreferredBackBufferHeight = 64;
        // Instancing buffers are structured buffers
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_10_0];
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var camera = new CameraComponent();
        var compositor = GraphicsCompositorHelper.CreateDefault(enablePostEffects: false, camera: camera);
        cameraRenderer = (SceneCameraRenderer)compositor.Game;

        var scene = new Scene();
        scene.Entities.Add(new Entity { camera });

        var model = new CubeProceduralModel().Generate(Services);
        model.Materials.Add(Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes = { Emissive = new MaterialEmissiveMapFeature(new ComputeColor(Color.White)) },
        }));
        model.Meshes.Add(new Mesh(model.Meshes[0]) { LodLevel = 1 });
        model.Meshes.Add(new Mesh(model.Meshes[0]) { LodLevel = 2 });
        model.LodScreenSizes.Add(0.5f);
        model.LodScreenSizes.Add(0.2f);
        model.CullScreenSize = 0.05f;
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

    /// <summary>
    /// The instance matrix which puts a cube of the given scale at the given distance in front of the camera.
    /// </summary>
    private Matrix InstanceAt(float distance, float scale = 1)
    {
        float z = usage switch
        {
            ModelTransformUsage.PreMultiply => scale - distance,
            ModelTransformUsage.PostMultiply => distance - 1,
            _ => -distance,
        };
        return Matrix.Scaling(scale) * Matrix.Translation(0, 0, z);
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
            Assert.NotNull(game.RenderModel.Instancing);

            game.entity.Remove<InstancingComponent>();
            await game.WaitFrames();
            Assert.Null(game.RenderModel.Instancing);
        });
    }
}
