// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Stride.Core.Mathematics;
using Stride.Games;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.Shadows;
using Xunit;
using System.Numerics;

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
    private bool modelOnTwoNodes;
    private bool modelHasSpheres = true;
    private bool modelHasBoxes = true;
    private bool modelHasUndrawnMesh;
    private bool modelSkinned;
    private float meshNodeScale = 1;
    private float entityScale = 1;
    private InstanceIdStage? instanceIdStage;
    private bool secondCamera;
    private bool readInstanceBuffers;
    private Matrix4x4[] uploadedWorld;
    private Matrix4x4[] uploadedWorldInverse;
    private TestPickingRenderer pickingRenderer;
    private bool pickingEnabled;
    private bool shadowedWall;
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
            model.Lods.Add(new ModelLod { ScreenSize = 0.5f });
            model.Lods.Add(new ModelLod { ScreenSize = 0.2f });
            model.Lods.Add(new ModelLod { ScreenSize = 0.05f });
        }
        if (instanceIdStage is { } stage)
        {
            for (int i = 0; i < model.Materials.Count; i++)
                model.Materials[i] = CreateInstanceIdMaterial(stage);
        }
        if (modelOnTwoNodes)
            SpreadOverTwoNodes(model);
        if (modelSkinned)
            SkinToTwoNodes(model);
        if (meshNodeScale != 1)
            PutOnScaledNode(model, meshNodeScale);
        if (!modelHasSpheres)
        {
            model.BoundingSphere = default;
            foreach (var mesh in model.Meshes)
                mesh.BoundingSphere = default;
        }
        if (!modelHasBoxes)
        {
            model.BoundingBox = default;
            foreach (var mesh in model.Meshes)
                mesh.BoundingBox = default;
        }
        if (modelHasUndrawnMesh)
            AddUndrawnMesh(model);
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
            entity.Transform.Rotation = Quaternion.CreateRotationY(MathUtil.Pi);
        }
        entity.Transform.Scale = new Vector3(entityScale);
        scene.Entities.Add(entity);

        if (secondCamera)
        {
            var renderer = new SceneCameraRenderer { Camera = cameraRenderer.Camera, Child = cameraRenderer.Child };
            compositor.Game = new SceneRendererCollection { Children = { cameraRenderer, renderer } };
        }

        if (pickingEnabled)
            AddPicking(compositor);
        if (shadowedWall)
            AddShadowedWall(scene);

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

    /// <summary>
    /// A material which outputs the colour of the instance ID, as the given shader stage sees it.
    /// </summary>
    private MaterialInstance CreateInstanceIdMaterial(InstanceIdStage stage)
    {
        var shader = stage == InstanceIdStage.Vertex ? "InstanceIdColorVertexStage" : "InstanceIdColorPixelStage";
        var descriptor = new MaterialDescriptor
        {
            Attributes = { Emissive = new MaterialEmissiveMapFeature(new ComputeShaderClassColor { MixinReference = shader }) },
        };
        if (stage == InstanceIdStage.Vertex)
        {
            descriptor.Attributes.Displacement = new MaterialDisplacementMapFeature(new ComputeShaderClassScalar { MixinReference = "InstanceIdFromVertexStage" })
            {
                ScaleAndBias = false,
            };
        }
        return Material.New(GraphicsDevice, descriptor);
    }

    private void AddPicking(GraphicsCompositor compositor)
    {
        var pickingStage = new RenderStage("Picking", "Picking");
        compositor.RenderStages.Add(pickingStage);
        var meshRenderFeature = compositor.RenderFeatures.OfType<MeshRenderFeature>().Single();
        meshRenderFeature.RenderFeatures.Add(new TestPickingRenderFeature());
        meshRenderFeature.RenderStageSelectors.Add(new SimpleGroupToRenderStageSelector
        {
            RenderStage = pickingStage,
            EffectName = "TestPickingShadingEffect.Picking",
        });
        pickingRenderer = new TestPickingRenderer { RenderStage = pickingStage };
        cameraRenderer.Child = new SceneRendererCollection { Children = { cameraRenderer.Child, pickingRenderer } };
    }

    /// <summary>
    /// A white wall 14 units in front of the camera, and a light which casts shadows on it, half a unit to the right for
    /// each unit of depth.
    /// </summary>
    private void AddShadowedWall(Scene scene)
    {
        var wall = new CubeProceduralModel().Generate(Services);
        wall.Materials.Add(Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(new Color4(1, 1, 1, 1))),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            },
        }));
        var wallEntity = new Entity { new ModelComponent { Model = wall } };
        wallEntity.Transform.Position = new Vector3(0, 0, -14.5f);
        wallEntity.Transform.Scale = new Vector3(20, 20, 1);
        scene.Entities.Add(wallEntity);

        var light = new Entity { new LightComponent { Type = new LightDirectional { Shadow = { Enabled = true } } } };
        light.Transform.Rotation = Quaternion.CreateRotationY(-MathF.Atan(0.5f));
        scene.Entities.Add(light);
    }

    /// <summary>
    /// Draws each mesh of the model twice, 4 units to the left and 4 units to the right of the model's origin.
    /// </summary>
    private static void SpreadOverTwoNodes(Model model)
    {
        model.Skeleton = new Skeleton
        {
            Nodes = [CreateNode("Root", -1, 0), CreateNode("Left", 0, -4), CreateNode("Right", 0, 4)],
        };
        foreach (var mesh in model.Meshes.ToArray())
        {
            mesh.NodeIndex = 1;
            model.Meshes.Add(new Mesh(mesh) { NodeIndex = 2 });
        }
        // The sphere of the cube does not cover the two nodes
        model.BoundingSphere = default;
    }

    /// <summary>
    /// Skins each mesh of the model to two bones which are both at the model's origin.
    /// </summary>
    private static void SkinToTwoNodes(Model model)
    {
        model.Skeleton = new Skeleton
        {
            Nodes = [CreateNode("Root", -1, 0), CreateNode("Left", 0, 0), CreateNode("Right", 0, 0)],
        };
        var bones = new[]
        {
            new MeshBoneDefinition { NodeIndex = 1, LinkToMeshMatrix = Matrix4x4.Identity },
            new MeshBoneDefinition { NodeIndex = 2, LinkToMeshMatrix = Matrix4x4.Identity },
        };
        foreach (var mesh in model.Meshes)
            mesh.Skinning = new MeshSkinningDefinition { Bones = bones };
    }

    /// <summary>
    /// Puts each mesh of the model on a node of the given scale. The bones of a skinned mesh keep their transforms.
    /// </summary>
    private static void PutOnScaledNode(Model model, float scale)
    {
        model.Skeleton ??= new Skeleton { Nodes = [CreateNode("Root", -1, 0)] };
        var node = CreateNode("Mesh", 0, 0);
        node.Transform.Scale = new Vector3(scale);
        var nodeIndex = model.Skeleton.Nodes.Length;
        model.Skeleton.Nodes = [.. model.Skeleton.Nodes, node];
        model.BoundingSphere = new BoundingSphere(Vector3.Zero, model.BoundingSphere.Radius * scale);
        foreach (var mesh in model.Meshes)
        {
            mesh.NodeIndex = nodeIndex;
            if (mesh.Skinning == null)
                continue;

            var bones = mesh.Skinning.Bones;
            for (int i = 0; i < bones.Length; i++)
                bones[i].LinkToMeshMatrix = Matrix4x4.CreateScale(scale);
        }
    }

    /// <summary>
    /// Adds a last mesh, on a node of its own, whose material has no passes.
    /// </summary>
    private static void AddUndrawnMesh(Model model)
    {
        model.Skeleton = new Skeleton { Nodes = [CreateNode("Root", -1, 0), CreateNode("Undrawn", 0, 0)] };
        model.Materials.Add(new Material());
        model.Meshes.Add(new Mesh(model.Meshes[0]) { NodeIndex = 1, MaterialIndex = model.Materials.Count - 1 });
    }

    /// <summary>
    /// Moves the two child nodes of the root to the left and to the right of the model's origin.
    /// </summary>
    private void MoveNodesApart(float distance)
    {
        var nodes = modelComponent.Skeleton.NodeTransformations;
        nodes[1].Transform.Position = new Vector3(-distance, 0, 0);
        nodes[2].Transform.Position = new Vector3(distance, 0, 0);
    }

    private static ModelNodeDefinition CreateNode(string name, int parentIndex, float x)
    {
        return new ModelNodeDefinition
        {
            Name = name,
            ParentIndex = parentIndex,
            Transform = new TransformTRS { Position = new Vector3(x, 0, 0), Rotation = Quaternion.Identity, Scale = Vector3.One },
            Flags = ModelNodeFlags.Default,
        };
    }

    protected override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);

        if (pixelsToRead != null)
        {
            var pixels = GraphicsDevice.Presenter.BackBuffer.ReadBack<Color>(GraphicsContext.CommandList).Wait();
            var width = GraphicsDevice.Presenter.BackBuffer.Width;
            pixelColors = pixelsToRead.Select(point => pixels[point.Y * width + point.X]).ToArray();
            pixelsToRead = null;
        }

        if (readInstanceBuffers)
        {
            var instancing = RenderModel.Instancing;
            uploadedWorld = instancing.InstanceWorldBuffer.ReadBack<Matrix4x4>(GraphicsContext.CommandList).Wait();
            uploadedWorldInverse = instancing.InstanceWorldInverseBuffer.ReadBack<Matrix4x4>(GraphicsContext.CommandList).Wait();
            readInstanceBuffers = false;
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
    /// Four instances, one in each quadrant of the screen, at levels 1, 0, 1 and 0. In a model with levels, the index of an
    /// instance within its level is therefore not its index in the array.
    /// </summary>
    private void SetInstancesAtMixedLevels()
    {
        instancingArray.UpdateWorldMatrices(MixedLevelMatrices());
    }

    private Matrix4x4[] MixedLevelMatrices()
    {
        return
        [
            InstanceAt(new Vector3(-1.391f, 1.391f, -6.718f)),
            InstanceAt(new Vector3(0.497f, 0.497f, -2.399f)),
            InstanceAt(new Vector3(-1.391f, -1.391f, -6.718f)),
            InstanceAt(new Vector3(0.497f, -0.497f, -2.399f)),
        ];
    }

    /// <summary>
    /// The instance matrix which puts a cube of the given scale with its centre at the given position.
    /// </summary>
    private Matrix4x4 InstanceAt(Vector3 position, float scale = 1)
    {
        // With the others than Ignore, the entity is half a turn around Y and one unit ahead of the camera
        var translation = usage switch
        {
            ModelTransformUsage.PreMultiply => new Vector3(position.X, position.Y, position.Z + scale),
            ModelTransformUsage.PostMultiply => new Vector3(-position.X, position.Y, -position.Z - 1) / entityScale,
            _ => position,
        };
        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(translation);
    }

    /// <summary>
    /// The instance matrix which puts a cube of the given scale at the given distance in front of the camera.
    /// </summary>
    private Matrix4x4 InstanceAt(float distance, float scale = 1)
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

    private RenderSystem RenderSystem => SceneSystem.GraphicsCompositor.RenderSystem;

    private async Task WaitFrames()
    {
        for (int i = 0; i < 3; i++)
            await Script.NextFrame();
    }

    /// <summary>
    /// Waits until the render system has drawn the given number of frames.
    /// </summary>
    private async Task WaitDrawnFrames(int count)
    {
        var lastFrame = RenderSystem.FrameCounter + count;
        while (RenderSystem.FrameCounter < lastFrame)
            await Script.NextFrame();
    }

    /// <summary>
    /// Puts a view of the test, which no renderer draws, on the Z axis, looking along it with the field of view of the camera.
    /// </summary>
    private static void PlaceAt(RenderView view, float z, float direction)
    {
        var position = new Vector3(0, 0, z);
        view.View = Matrix4x4.CreateLookAt(position, position + new Vector3(0, 0, direction), Vector3.UnitY);
        view.Projection = Matrix4x4.CreatePerspectiveFieldOfView(MathUtil.PiOverFour, 1, 0.1f, 100);
        view.ViewProjection = view.View * view.Projection;
        view.NearClipPlane = 0.1f;
        view.FarClipPlane = 100;
    }

    /// <summary>
    /// Collects a view of the test in the current frame, and returns the LOD levels of the collected meshes.
    /// </summary>
    private int[] Collect(RenderView view)
    {
        Prepare(view);
        SceneSystem.SceneInstance.VisibilityGroups.Single().TryCollect(view);
        return Levels(view);
    }

    /// <summary>
    /// Copies the collected objects of a view to another one, and returns their LOD levels.
    /// </summary>
    private int[] Copy(RenderView source, RenderView target)
    {
        Prepare(target);
        SceneSystem.SceneInstance.VisibilityGroups.Single().Copy(source, target);
        return Levels(target);
    }

    private void Prepare(RenderView view)
    {
        view.RenderObjects.Clear(false);
        view.RenderStages.Clear();
        foreach (var renderStage in RenderSystem.RenderStages)
            view.RenderStages.Add(renderStage);
    }

    private static int[] Levels(RenderView view)
    {
        var levels = new List<int>();
        foreach (var renderObject in view.RenderObjects)
            levels.Add(((RenderMesh)renderObject).Mesh.LodLevel);
        return levels.Order().ToArray();
    }

    private int[] InstanceLevels(RenderView view) => RenderModel.Instancing.GetViewInstances(view).Levels;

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

    public enum InstanceIdStage
    {
        Vertex,
        Pixel,
    }

    private static readonly Color[] InstanceIdColors = [Color.Red, new Color(0, 255, 0), Color.Blue, Color.White];

    [Theory]
    [InlineData(InstanceIdStage.Vertex, false)]
    [InlineData(InstanceIdStage.Pixel, false)]
    [InlineData(InstanceIdStage.Vertex, true)]
    [InlineData(InstanceIdStage.Pixel, true)]
    public void ShadersSeeTheIndexOfAnInstanceInTheArray(InstanceIdStage stage, bool hasLevels)
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore) { instanceIdStage = stage, modelHasLevels = hasLevels };
        Run(game, async () =>
        {
            // The buffers then have to grow
            game.SetInstances(2.5f);
            await game.WaitFrames();
            game.SetInstancesAtMixedLevels();
            await game.WaitFrames();

            var colors = await game.ReadPixels(QuadrantCenters);
            Assert.Equal(InstanceIdColors, colors);
        });
    }

    [Fact]
    public void TheMatricesOfAllLevelsAndCamerasAreUploadedOnceInArrayOrder()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore) { secondCamera = true };
        Run(game, async () =>
        {
            var matrices = game.MixedLevelMatrices();
            game.instancingArray.UpdateWorldMatrices(matrices);
            await game.WaitFrames();

            game.readInstanceBuffers = true;
            await game.WaitDrawnFrames(2);

            Assert.Equal(2, game.RenderModel.Instancing.Views.Count);
            Assert.Equal(matrices, game.uploadedWorld.Take(matrices.Length));
            Assert.Equal(game.instancingArray.WorldInverseMatrices.Take(matrices.Length), game.uploadedWorldInverse.Take(matrices.Length));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PickingGivesTheIndexOfAnInstanceInTheArray(bool hasLevels)
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore) { pickingEnabled = true, modelHasLevels = hasLevels };
        Run(game, async () =>
        {
            game.SetInstancesAtMixedLevels();
            await game.WaitFrames();

            var picked = QuadrantCenters.Select(point => game.pickingRenderer.Pixels[point.Y * TestPickingRenderer.Size + point.X].X);
            Assert.Equal(new[] { 0, 1, 2, 3 }, picked.Select(value => (int)MathF.Round((value - TestPickingRenderFeature.ComponentId) * 1024)));
        });
    }

    [Fact]
    public void InstancesInUserBuffersHaveTheIndexOfTheirMatrices()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore) { instanceIdStage = InstanceIdStage.Pixel };
        Run(game, async () =>
        {
            // The list of indices then has to grow
            game.SetInstances(2.5f);
            await game.WaitFrames();

            var worldMatrices = game.MixedLevelMatrices();
            var worldInverseMatrices = new Matrix4x4[worldMatrices.Length];
            for (int i = 0; i < worldMatrices.Length; i++)
                Matrix4x4.InvertSafe(worldMatrices[i], out worldInverseMatrices[i]);
            var flags = BufferFlags.ShaderResource | BufferFlags.StructuredBuffer;
            using var worldBuffer = Stride.Graphics.Buffer.New(game.GraphicsDevice, worldMatrices, flags, CpuAccess.None);
            using var worldInverseBuffer = Stride.Graphics.Buffer.New(game.GraphicsDevice, worldInverseMatrices, flags, CpuAccess.None);
            game.entity.Get<InstancingComponent>().Type = new InstancingUserBuffer
            {
                InstanceCount = worldMatrices.Length,
                BoundingBox = new BoundingBox(new Vector3(-100), new Vector3(100)),
                InstanceWorldBuffer = worldBuffer,
                InstanceWorldInverseBuffer = worldInverseBuffer,
            };
            await game.WaitFrames();

            var colors = await game.ReadPixels(QuadrantCenters);
            Assert.Equal(InstanceIdColors, colors);

            game.entity.Remove<InstancingComponent>();
            await game.WaitFrames();
        });
    }

    [Fact]
    public void InstancesAtEachLevelCastTheirShadows()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore) { shadowedWall = true };
        Run(game, async () =>
        {
            // Levels 1, 0, 1 and 0
            game.instancingArray.UpdateWorldMatrices(
            [
                game.InstanceAt(new Vector3(-2, 1.5f, -8)),
                game.InstanceAt(new Vector3(-0.9f, 1, -3)),
                game.InstanceAt(new Vector3(-2, -1.5f, -8)),
                game.InstanceAt(new Vector3(-0.9f, -1, -3)),
            ]);
            await game.WaitFrames();
            Assert.Equal(new[] { 1, 0, 1, 0 }, game.InstanceLevels(game.cameraRenderer.RenderView));

            // The wall between the shadows, then the shadow of each instance
            var colors = await game.ReadPixels(new Point(150, 128), new Point(150, 95), new Point(230, 106), new Point(150, 161), new Point(230, 150));
            Assert.True(colors[0].R > 100, $"The wall is not lit: {colors[0]}");
            Assert.All(colors.Skip(1), color => Assert.True(color.R < 40, $"A shadow is missing: {string.Join(", ", colors)}"));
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
            // The levels without instances are not collected
            var view = new RenderView();
            PlaceAt(view, 0, -1);
            Assert.Equal(new[] { 0 }, game.Collect(view));
        });
    }

    [Fact]
    public void InstancesWhichAllPickOneLevelAreEachDrawnAtTheirPosition()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.instancingArray.UpdateWorldMatrices(
            [
                game.InstanceAt(new Vector3(-1.391f, 1.391f, -6.718f)),
                game.InstanceAt(new Vector3(1.391f, 1.391f, -6.718f)),
                game.InstanceAt(new Vector3(-1.391f, -1.391f, -6.718f)),
                game.InstanceAt(new Vector3(1.391f, -1.391f, -6.718f)),
            ]);
            await game.WaitFrames();

            var colors = await game.ReadPixels(QuadrantCenters);
            var green = new Color(0, 255, 0);
            Assert.Equal(new[] { green, green, green, green }, colors);
            Assert.Equal(new[] { 0, 4, 0 }, game.InstanceCounts());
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
            var buffer = instancing.GetViewInstances(game.cameraRenderer.RenderView).IndexBuffers[0];
            Assert.False(buffer.IsDisposed);

            game.entity.Remove<InstancingComponent>();
            await game.WaitFrames();
            Assert.Null(game.RenderModel.Instancing);
            Assert.Empty(instancing.Views);
            Assert.True(buffer.IsDisposed);
        });
    }

    [Theory]
    [InlineData(RenderGroupMask.All)]
    // The view which is left does not draw the model
    [InlineData(RenderGroupMask.Group31)]
    public void AViewWhichIsNoLongerDrawnReleasesItsBuffers(RenderGroupMask newRenderMask)
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(2.5f);
            await game.WaitFrames();
            var instancing = game.RenderModel.Instancing;
            var oldView = game.cameraRenderer.RenderView;
            var buffer = instancing.GetViewInstances(oldView).IndexBuffers[0];

            // Another camera renderer draws the same scene with its own view
            var renderer = new SceneCameraRenderer { Camera = game.cameraRenderer.Camera, Child = game.cameraRenderer.Child, RenderMask = newRenderMask };
            game.SceneSystem.GraphicsCompositor.Game = renderer;
            // Longer than a view keeps its LOD state
            await game.WaitDrawnFrames(RenderModel.LodStateFrames + 3);

            Assert.Equal(renderer.RenderView, Assert.Single(instancing.Views).View);
            Assert.True(buffer.IsDisposed);
        });
    }

    [Fact]
    public void APostMultipliedInstanceHasTheSizeOfItsMeshesOnTheirNodes()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.PostMultiply) { modelOnTwoNodes = true };
        Run(game, async () =>
        {
            // The two cubes of an instance span a sphere of radius 4.87, so its Screen size at distance d is 11.75 / d
            game.SetInstances(15, 40, 100);
            await game.WaitFrames();

            Assert.Equal(new[] { 0, 1, 2 }, game.InstanceLevels(game.cameraRenderer.RenderView));
        });
    }

    [Theory]
    [InlineData(ModelTransformUsage.Ignore)]
    [InlineData(ModelTransformUsage.PreMultiply)]
    [InlineData(ModelTransformUsage.PostMultiply)]
    public void SkinnedInstancesPickTheSameLevelsInEveryPose(ModelTransformUsage usage)
    {
        var game = new TestModelLodInstancing(usage) { modelSkinned = true };
        Run(game, async () =>
        {
            // The second instance is twice as large
            game.instancingArray.UpdateWorldMatrices([game.InstanceAt(7), game.InstanceAt(7, 2)]);
            await game.WaitFrames();
            var view = game.cameraRenderer.RenderView;
            Assert.Equal(new[] { 1, 0 }, game.InstanceLevels(view));

            // The sphere of the component grows from a radius of 0.87 to 2.87
            game.MoveNodesApart(2);
            await game.WaitFrames();
            Assert.Equal(new[] { 1, 0 }, game.InstanceLevels(view));
        });
    }

    [Theory]
    // With Ignore, the instance matrix replaces the node, so only the cube itself counts
    [InlineData(ModelTransformUsage.Ignore, 7)]
    [InlineData(ModelTransformUsage.PreMultiply, 40)]
    [InlineData(ModelTransformUsage.PostMultiply, 40)]
    public void InstancesWithMeshesOnAnimatedNodesPickTheSameLevelInEveryPose(ModelTransformUsage usage, float distance)
    {
        var game = new TestModelLodInstancing(usage) { modelOnTwoNodes = true };
        Run(game, async () =>
        {
            game.SetInstances(distance);
            await game.WaitFrames();
            var view = game.cameraRenderer.RenderView;
            Assert.Equal(new[] { 1 }, game.InstanceLevels(view));

            // The sphere of the component grows from a radius of 4.87 to 12.87
            game.MoveNodesApart(12);
            await game.WaitFrames();
            Assert.Equal(new[] { 1 }, game.InstanceLevels(view));
        });
    }

    [Theory]
    [InlineData(ModelTransformUsage.Ignore, 1)]
    [InlineData(ModelTransformUsage.PreMultiply, 0)]
    [InlineData(ModelTransformUsage.PostMultiply, 0)]
    public void TheScaleOfTheEntityScalesTheInstancesWhichUseIt(ModelTransformUsage usage, int level)
    {
        var game = new TestModelLodInstancing(usage) { entityScale = 2 };
        Run(game, async () =>
        {
            game.SetInstances(7);
            await game.WaitFrames();

            Assert.Equal(new[] { level }, game.InstanceLevels(game.cameraRenderer.RenderView));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AScaledNodeDoesNotScaleInstancesWhichIgnoreTheWorld(bool skinned)
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore) { modelSkinned = skinned, meshNodeScale = 4 };
        Run(game, async () =>
        {
            game.SetInstances(7);
            await game.WaitFrames();

            Assert.Equal(new[] { 1 }, game.InstanceLevels(game.cameraRenderer.RenderView));
        });
    }

    [Theory]
    [InlineData(ModelTransformUsage.Ignore)]
    [InlineData(ModelTransformUsage.PreMultiply)]
    [InlineData(ModelTransformUsage.PostMultiply)]
    public void InstancesWithoutBoundingSpheresPickTheLevelsOfTheirBoundingBoxes(ModelTransformUsage usage)
    {
        var game = new TestModelLodInstancing(usage) { modelHasSpheres = false };
        Run(game, async () =>
        {
            game.SetInstances(7);
            await game.WaitFrames();

            Assert.Equal(new[] { 1 }, game.InstanceLevels(game.cameraRenderer.RenderView));
        });
    }

    [Theory]
    [InlineData(ModelTransformUsage.Ignore)]
    [InlineData(ModelTransformUsage.PreMultiply)]
    [InlineData(ModelTransformUsage.PostMultiply)]
    public void InstancesWithoutBoundsDrawLevelZeroAndAreNeverCulled(ModelTransformUsage usage)
    {
        var game = new TestModelLodInstancing(usage) { modelHasSpheres = false, modelHasBoxes = false };
        Run(game, async () =>
        {
            game.SetInstances(60);
            await game.WaitFrames();

            Assert.Equal(new[] { 0 }, game.InstanceLevels(game.cameraRenderer.RenderView));
        });
    }

    [Fact]
    public void APostMultipliedInstanceWithAMeshWithoutPassesPicksItsLevel()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.PostMultiply) { modelHasUndrawnMesh = true };
        Run(game, async () =>
        {
            game.SetInstances(7);
            await game.WaitFrames();

            Assert.Equal(new[] { 1 }, game.InstanceLevels(game.cameraRenderer.RenderView));
        });
    }

    [Fact]
    public void InstancesOfAnotherModelDoNotKeepTheFrozenCull()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(60);
            await game.WaitFrames();
            var view = game.cameraRenderer.RenderView;
            Assert.Equal(new[] { RenderModel.CulledLevel }, game.InstanceLevels(view));
            game.RenderSystem.FreezeLodLevels = true;

            var model = game.modelComponent.Model;
            var other = new Model { BoundingBox = model.BoundingBox, BoundingSphere = model.BoundingSphere };
            other.Materials.AddRange(model.Materials);
            other.Meshes.AddRange(model.Meshes);
            other.Lods.Add(new ModelLod { ScreenSize = 0.5f });
            other.Lods.Add(new ModelLod { ScreenSize = 0.2f });
            game.modelComponent.Model = other;
            await game.WaitFrames();

            Assert.Equal(new[] { 2 }, game.InstanceLevels(view));
        });
    }

    [Fact]
    public void NothingIsCollectedWhenAllInstancesAreBelowTheCullSize()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(60);
            await game.WaitFrames();

            var view = new RenderView();
            PlaceAt(view, 0, -1);
            Assert.Empty(game.Collect(view));
        });
    }

    [Fact]
    public void InstanceKeepsItsLevelWithinTheMarginAroundAThreshold()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            await game.WaitFrames();
            var view = game.cameraRenderer.RenderView;

            // The margin spans Screen sizes 0.45 to 0.55, and the distances give 0.60, 0.47 and 0.40
            game.SetInstances(3.5f);
            await game.WaitFrames();
            Assert.Equal(new[] { 0 }, game.InstanceLevels(view));

            game.SetInstances(4.45f);
            await game.WaitFrames();
            Assert.Equal(new[] { 0 }, game.InstanceLevels(view));

            game.SetInstances(5.2f);
            await game.WaitFrames();
            Assert.Equal(new[] { 1 }, game.InstanceLevels(view));
        });
    }

    [Fact]
    public void AViewWhichSkipsFramesKeepsTheLevelsOfItsInstances()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            var view = new RenderView();
            PlaceAt(view, 0, -1);
            game.SetInstances(3.5f);
            await game.WaitFrames();
            Assert.Equal(new[] { 0 }, game.Collect(view));

            // Within the margin, at Screen size 0.47
            game.SetInstances(4.45f);
            await game.WaitDrawnFrames(3);
            Assert.Equal(new[] { 0 }, game.Collect(view));
        });
    }

    [Fact]
    public void EachCameraPicksTheLevelsOfTheInstancesForItself()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(3, 9);
            await game.WaitFrames();
            var view = new RenderView();
            var other = new RenderView();
            PlaceAt(view, 0, -1);
            // Looks back from behind the second instance
            PlaceAt(other, -12, 1);

            game.Collect(view);
            game.Collect(other);

            // The other view is 9 from the first instance and 3 from the second one
            Assert.Equal(new[] { 0, 1 }, game.InstanceLevels(view));
            Assert.Equal(new[] { 1, 0 }, game.InstanceLevels(other));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShadowViewCollectsTheInstanceLevelsOfItsCameraView(bool shadowFirst)
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(7, 25);
            await game.WaitFrames();
            var view = new RenderView();
            var shadow = new ShadowMapRenderView { RenderView = view };
            PlaceAt(view, 0, -1);
            // Near the second instance
            PlaceAt(shadow, -28, 1);

            Assert.Equal(new[] { 1, 2 }, game.Collect(shadowFirst ? shadow : view));
            Assert.Equal(new[] { 1, 2 }, game.Collect(shadowFirst ? view : shadow));
            Assert.Null(game.RenderModel.Instancing.GetViewInstances(shadow));
        });
    }

    [Fact]
    public void CopiedViewDrawsTheInstanceLevelsOfItsSource()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(8);
            await game.WaitFrames();
            var view = new RenderView();
            var eye = new RenderView();
            PlaceAt(view, 0, -1);
            PlaceAt(eye, -5, -1);

            game.Collect(view);

            Assert.Equal(new[] { 1 }, game.Copy(view, eye));
            Assert.Same(view, eye.LodView);
        });
    }

    [Fact]
    public void ForcedLevelAppliesToAllInstances()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            await game.WaitFrames();
            game.RenderSystem.ForcedLodLevel = 2;
            game.SetInstances(3, 8, 60);
            await game.WaitFrames();

            Assert.Equal(new[] { 0, 0, 3 }, game.InstanceCounts());
        });
    }

    [Fact]
    public void FrozenInstancesKeepTheirLevels()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            game.SetInstances(7);
            await game.WaitFrames();
            Assert.Equal(new[] { 0, 1, 0 }, game.InstanceCounts());

            game.RenderSystem.FreezeLodLevels = true;
            game.SetInstances(3);
            await game.WaitFrames();
            Assert.Equal(new[] { 0, 1, 0 }, game.InstanceCounts());
        });
    }

    [Fact]
    public void InstancesInUserBuffersAreDrawnAtLevelZeroAndNeverCulled()
    {
        var game = new TestModelLodInstancing(ModelTransformUsage.Ignore);
        Run(game, async () =>
        {
            // The entity, at distance 100, is below the Cull size; the instance is only known to the GPU
            Matrix4x4[] worldMatrices = [game.InstanceAt(2.5f)];
            Matrix4x4.InvertSafe(worldMatrices[0], out var worldInverse);
            Matrix4x4[] worldInverseMatrices = [worldInverse];
            await game.WaitFrames();
            var flags = BufferFlags.ShaderResource | BufferFlags.StructuredBuffer;
            using var worldBuffer = Stride.Graphics.Buffer.New(game.GraphicsDevice, worldMatrices, flags, CpuAccess.None);
            using var worldInverseBuffer = Stride.Graphics.Buffer.New(game.GraphicsDevice, worldInverseMatrices, flags, CpuAccess.None);
            game.entity.Get<InstancingComponent>().Type = new InstancingUserBuffer
            {
                InstanceCount = 1,
                BoundingBox = new BoundingBox(new Vector3(-100), new Vector3(100)),
                InstanceWorldBuffer = worldBuffer,
                InstanceWorldInverseBuffer = worldInverseBuffer,
            };
            await game.WaitFrames();

            var view = new RenderView();
            PlaceAt(view, 0, -1);
            Assert.Equal(new[] { 0 }, game.Collect(view));
            // In the middle of the screen
            var colors = await game.ReadPixels(new Point(128, 128));
            Assert.Equal(new[] { Color.Red }, colors);

            game.entity.Remove<InstancingComponent>();
            await game.WaitFrames();
        });
    }
}
