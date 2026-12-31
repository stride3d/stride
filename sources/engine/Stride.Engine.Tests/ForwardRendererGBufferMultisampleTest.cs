// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using System.Threading.Tasks;
using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.ProceduralModels;
using System.Numerics;

namespace Stride.Engine.Tests;

/// <summary>
/// Checks that the <see cref="ForwardRenderer"/> builds the GBuffer stage pipelines for the sample count of the depth buffer it draws into.
/// </summary>
public class ForwardRendererGBufferMultisampleTest : EngineTestBase
{
    private RenderStage gBufferStage;
    private MultisampleCount gBufferSampleCount;
    private MultisampleCount opaqueSampleCount;
    private int gBufferRenderObjectCount;

    public ForwardRendererGBufferMultisampleTest()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var compositor = SceneSystem.GraphicsCompositor;
        var forwardRenderer = (ForwardRenderer)compositor.SingleView;

        gBufferStage = new RenderStage("GBuffer", "GBuffer");
        compositor.RenderStages.Add(gBufferStage);
        var meshRenderFeature = compositor.RenderFeatures.OfType<MeshRenderFeature>().First();
        meshRenderFeature.RenderStageSelectors.Add(new MeshTransparentRenderStageSelector
        {
            OpaqueRenderStage = gBufferStage,
            EffectName = "StrideForwardShadingEffect.ZPrepass",
        });
        forwardRenderer.GBufferRenderStage = gBufferStage;
        forwardRenderer.LightProbes = true;
        forwardRenderer.MSAALevel = MultisampleCount.X4;

        var material = Content.Load<Material>("NoTessellation");
        var sphere = new SphereProceduralModel { Radius = 50, Tessellation = 5, MaterialInstance = { Material = material } };
        var entity = new Entity("Sphere") { new ModelComponent(new ProceduralModelDescriptor(sphere).GenerateModel(Services)) };
        Scene.Entities.Add(entity);

        var camera = new TestCamera(compositor);
        CameraComponent = camera.Camera;
        Script.Add(camera);
        camera.Position = new Vector3(50, 90, 160);
        camera.SetTarget(entity, true);
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(3, () =>
        {
            var forwardRenderer = (ForwardRenderer)SceneSystem.GraphicsCompositor.SingleView;
            gBufferSampleCount = forwardRenderer.GBufferRenderStage.Output.MultisampleCount;
            opaqueSampleCount = forwardRenderer.OpaqueRenderStage.Output.MultisampleCount;
            gBufferRenderObjectCount = SceneSystem.GraphicsCompositor.RenderFeatures
                .OfType<RootRenderFeature>()
                .SelectMany(feature => feature.RenderObjects)
                .Count(renderObject => renderObject.ActiveRenderStages[gBufferStage.Index].Active);
        });
    }

    [Fact]
    public void GBufferPipelinesUseTheDepthBufferSampleCount()
    {
        RunGameTest(this);

        Assert.True(gBufferRenderObjectCount > 0);
        Assert.NotEqual(MultisampleCount.None, opaqueSampleCount);
        Assert.Equal(opaqueSampleCount, gBufferSampleCount);
    }
}
