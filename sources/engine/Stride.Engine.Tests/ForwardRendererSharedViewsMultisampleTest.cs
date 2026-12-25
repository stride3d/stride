// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.ProceduralModels;
using System.Numerics;

namespace Stride.Engine.Tests;

/// <summary>
/// Checks that one <see cref="ForwardRenderer"/> drawing two views with different depth formats in a frame draws each view
/// with the multisample count its pipelines were built for, and logs the fallback warning once per requested level and format.
/// </summary>
public class ForwardRendererSharedViewsMultisampleTest : EngineTestBase
{
    private readonly List<string> warnings = [];
    private readonly List<DrawnView> drawnViews = [];
    private readonly PixelFormat[] viewFormats = new PixelFormat[2];
    private readonly Dictionary<PixelFormat, MultisampleCount> expectedCounts = [];

    public ForwardRendererSharedViewsMultisampleTest()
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

        // Two views of one renderer with different depth formats. Make the sample limit of the second format lower than
        // the first, as it is on some devices, so the two views clamp the requested level differently.
        var compositor = SceneSystem.GraphicsCompositor;
        var original = (ForwardRenderer)compositor.SingleView;
        viewFormats[0] = ForwardRenderer.DepthBufferFormat;
        viewFormats[1] = PixelFormat.D32_Float;
        LowerMultisampleLimit(viewFormats[1], MultisampleCount.X4);

        var forwardRenderer = new RecordingForwardRenderer
        {
            DrawnViews = drawnViews,
            OpaqueRenderStage = original.OpaqueRenderStage,
            TransparentRenderStage = original.TransparentRenderStage,
            GBufferRenderStage = original.GBufferRenderStage,
            PostEffects = original.PostEffects,
            Clear = original.Clear,
            MSAALevel = MultisampleCount.X8,
        };
        forwardRenderer.ShadowMapRenderStages.AddRange(original.ShadowMapRenderStages);
        compositor.SingleView = forwardRenderer;

        var views = new SceneRendererCollection();
        foreach (var format in viewFormats)
            views.Add(new DepthFormatRenderer { Format = format, Child = new SceneCameraRenderer { Camera = compositor.Cameras[0], Child = forwardRenderer } });
        compositor.Game = views;
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        // Draw a few frames so a warning logged every frame shows
        FrameGameSystem.Draw(1, () =>
        {
            foreach (var format in viewFormats)
                expectedCounts[format] = ExpectedCount(format);
        });
        FrameGameSystem.Draw(5, () => { });
    }

    private void OnMessageLogged(ILogMessage message)
    {
        if (message.Module == nameof(ForwardRenderer) && message.Text.StartsWith("Multisample count", StringComparison.Ordinal))
            warnings.Add(message.Text);
    }

    private void LowerMultisampleLimit(PixelFormat format, MultisampleCount limit)
    {
        var map = (GraphicsDeviceFeatures.FeaturesPerFormat[])typeof(GraphicsDeviceFeatures)
            .GetField("mapFeaturesPerFormat", BindingFlags.NonPublic | BindingFlags.Instance)
            .GetValue(GraphicsDevice.Features);

        var features = map[(int)format];
        if (features.MultisampleCountMax > limit)
            map[(int)format] = new GraphicsDeviceFeatures.FeaturesPerFormat(format, limit, features.ComputeShaderFormatSupport, features.FormatSupport);
    }

    private MultisampleCount ExpectedCount(PixelFormat depthFormat)
    {
        var colorMax = GraphicsDevice.Features[PixelFormat.R16G16B16A16_Float].MultisampleCountMax;
        var depthMax = GraphicsDevice.Features[depthFormat].MultisampleCountMax;
        return GraphicsDevice.Features.HasMultiSampleDepthAsSRV
            ? (MultisampleCount)Math.Min((int)MultisampleCount.X8, Math.Min((int)colorMax, (int)depthMax))
            : MultisampleCount.None;
    }

    [Fact]
    public void SharedRendererDrawsEachViewWithItsOwnMultisampleCount()
    {
        GlobalLogger.GlobalMessageLogged += OnMessageLogged;
        try
        {
            RunGameTest(this);
        }
        finally
        {
            GlobalLogger.GlobalMessageLogged -= OnMessageLogged;
        }

        // Both views drew in every frame, each with the count of its own depth format
        Assert.NotEmpty(drawnViews);
        Assert.Equal(0, drawnViews.Count % 2);
        foreach (var drawn in drawnViews)
        {
            var expected = expectedCounts[drawn.DepthFormat];
            Assert.Equal(expected, drawn.StageOutputCount);
            Assert.Equal(expected, drawn.RenderTargetCount);
            Assert.Equal(expected, drawn.DepthBufferCount);
        }

        Assert.Equal(viewFormats, drawnViews.Take(2).Select(drawn => drawn.DepthFormat));

        // One warning per format whose limit is below the requested level, however many frames were drawn
        var clampedFormats = viewFormats.Count(format => expectedCounts[format] != MultisampleCount.X8);
        Assert.Equal(clampedFormats, warnings.Count);
    }

    private readonly record struct DrawnView(PixelFormat DepthFormat, MultisampleCount StageOutputCount, MultisampleCount RenderTargetCount, MultisampleCount DepthBufferCount);

    private sealed class RecordingForwardRenderer : ForwardRenderer
    {
        public List<DrawnView> DrawnViews { get; init; }

        protected override void DrawView(RenderContext context, RenderDrawContext drawContext, int eyeIndex, int eyeCount)
        {
            var output = context.RenderView.GetRenderStageOutput(OpaqueRenderStage);
            var commandList = drawContext.CommandList;
            DrawnViews.Add(new DrawnView(output.DepthStencilFormat, output.MultisampleCount, commandList.RenderTarget.MultisampleCount, commandList.DepthStencilBuffer.MultisampleCount));

            base.DrawView(context, drawContext, eyeIndex, eyeCount);
        }
    }

    /// <summary>
    /// Draws its child into the output with a depth buffer of its own format.
    /// </summary>
    private sealed class DepthFormatRenderer : SceneRendererBase
    {
        public PixelFormat Format { get; set; }

        public ISceneRenderer Child { get; set; }

        protected override void CollectCore(RenderContext context)
        {
            base.CollectCore(context);

            using (context.SaveRenderOutputAndRestore())
            {
                context.RenderOutput.DepthStencilFormat = Format;
                Child?.Collect(context);
            }
        }

        protected override void DrawCore(RenderContext context, RenderDrawContext drawContext)
        {
            using (drawContext.PushRenderTargetsAndRestore())
            {
                var output = drawContext.CommandList.RenderTarget;
                var depthBuffer = PushScopedResource(context.Allocator.GetTemporaryTexture2D(output.ViewWidth, output.ViewHeight, Format, TextureFlags.DepthStencil | TextureFlags.ShaderResource));
                drawContext.CommandList.SetRenderTargetAndViewport(depthBuffer, output);

                Child?.Draw(drawContext);
            }
        }
    }
}
