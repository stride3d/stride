// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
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
/// Checks that a change of <see cref="ForwardRenderer.MSAALevel"/> applies from the next frame, clamped to what the device supports.
/// </summary>
public class ForwardRendererMultisampleTest : EngineTestBase
{
    private MultisampleCount requested;

    private MultisampleCount outputBefore;
    private MultisampleCount actualAfter;
    private MultisampleCount outputAfter;
    private MultisampleCount outputReset;
    private MultisampleCount expectedAfter;

    public ForwardRendererMultisampleTest()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var material = Content.Load<Material>("NoTessellation");
        var sphere = new SphereProceduralModel { Radius = 50, Tessellation = 5, MaterialInstance = { Material = material } };
        var entity = new Entity("Sphere") { new ModelComponent(new ProceduralModelDescriptor(sphere).GenerateModel(Services)) };
        Scene.Entities.Add(entity);

        var camera = new TestCamera(SceneSystem.GraphicsCompositor);
        CameraComponent = camera.Camera;
        Script.Add(camera);
        camera.Position = new Vector3(50, 90, 160);
        camera.SetTarget(entity, true);
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        var forwardRenderer = () => (ForwardRenderer)SceneSystem.GraphicsCompositor.SingleView;

        FrameGameSystem.Draw(2, () => outputBefore = forwardRenderer().OpaqueRenderStage.Output.MultisampleCount);
        FrameGameSystem.Draw(3, () => forwardRenderer().MSAALevel = requested);
        FrameGameSystem.Draw(5, () =>
        {
            var renderer = forwardRenderer();
            actualAfter = renderer.ActualMultisampleCount;
            outputAfter = renderer.OpaqueRenderStage.Output.MultisampleCount;
            expectedAfter = ExpectedCount(requested, renderer.OpaqueRenderStage.Output.DepthStencilFormat);
        });
        FrameGameSystem.Draw(6, () => forwardRenderer().MSAALevel = MultisampleCount.None);
        FrameGameSystem.Draw(8, () => outputReset = forwardRenderer().OpaqueRenderStage.Output.MultisampleCount);
    }

    private MultisampleCount ExpectedCount(MultisampleCount level, PixelFormat depthFormat)
    {
        if (!GraphicsDevice.Features.HasMultiSampleDepthAsSRV)
            return MultisampleCount.None;

        var colorMax = GraphicsDevice.Features[PixelFormat.R16G16B16A16_Float].MultisampleCountMax;
        var depthMax = GraphicsDevice.Features[depthFormat].MultisampleCountMax;
        return (MultisampleCount)Math.Min((int)level, Math.Min((int)colorMax, (int)depthMax));
    }

    [Fact]
    public void MSAALevelChangeAppliesNextFrame()
    {
        requested = MultisampleCount.X4;
        RunGameTest(this);

        Assert.Equal(MultisampleCount.None, outputBefore);
        Assert.Equal(expectedAfter, actualAfter);
        Assert.Equal(expectedAfter, outputAfter);
        Assert.Equal(MultisampleCount.None, outputReset);
    }

    [Fact]
    public void MSAALevelIsClampedToDeviceSupport()
    {
        requested = MultisampleCount.X8;
        RunGameTest(this);

        Assert.Equal(expectedAfter, actualAfter);
        Assert.Equal(expectedAfter, outputAfter);
    }
}
