// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.Images;
using Stride.Rendering.Sprites;
using System.Numerics;

namespace Stride.Engine.Tests;

/// <summary>
/// Checks that the depth the <see cref="ForwardRenderer"/> hands to post effects under MSAA includes what the transparent
/// stage wrote, when the transparent stage binds a writable depth view.
/// </summary>
public class ForwardRendererMsaaTransparentDepthTest : EngineTestBase
{
    private DepthProbe probe;

    public ForwardRendererMsaaTransparentDepthTest()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        GraphicsDeviceManager.PreferredDepthStencilFormat = PixelFormat.D24_UNorm_S8_UInt;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        // Without read-only depth views the transparent stage binds the writable depth view
        var featuresField = typeof(GraphicsDevice).GetField("features", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object features = featuresField.GetValue(GraphicsDevice)!;
        typeof(GraphicsDeviceFeatures).GetField(nameof(GraphicsDeviceFeatures.HasDepthAsReadOnlyRT))!.SetValue(features, false);
        featuresField.SetValue(GraphicsDevice, features);

        probe = new DepthProbe(this);
        var forwardRenderer = (ForwardRenderer)SceneSystem.GraphicsCompositor.SingleView;
        forwardRenderer.MSAALevel = MultisampleCount.X4;
        forwardRenderer.BindDepthAsResourceDuringTransparentRendering = true;
        forwardRenderer.PostEffects = probe;

        // The opaque stage draws nothing: only this sprite writes depth, in the transparent stage
        var white = new Color[64 * 64];
        Array.Fill(white, Color.White);
        var texture = Texture.New2D(GraphicsDevice, 64, 64, PixelFormat.R8G8B8A8_UNorm, white);
        var sprite = new Entity { new SpriteComponent { SpriteProvider = new SpriteFromTexture { Texture = texture } } };
        sprite.Transform.Position = new Vector3(0, 0, -5);
        sprite.Transform.Scale = new Vector3(5);
        Scene.Entities.Add(sprite);
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(5, () => { });
    }

    [Fact]
    public void PostEffectsGetDepthWrittenByTheTransparentStage()
    {
        RunGameTest(this);

        Assert.True(probe.Captured, "The post effects were not drawn.");
        Assert.True(probe.Corner > 0.5f, $"Expected the clear depth in the corner, got {probe.Corner}.");
        Assert.True(probe.Center < probe.Corner - 1e-3f, $"Expected the sprite depth in the centre, got {probe.Center} (corner {probe.Corner}).");
    }

    /// <summary>
    /// Reads two pixels of the depth buffer the renderer hands to the post effects.
    /// </summary>
    private sealed class DepthProbe(ForwardRendererMsaaTransparentDepthTest test) : IPostProcessingEffects
    {
        public bool Captured;
        public float Center;
        public float Corner;

        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name => nameof(DepthProbe);
        public bool RequiresVelocityBuffer => false;
        public bool RequiresNormalBuffer => false;
        public bool RequiresSpecularRoughnessBuffer => false;

        public void Collect(RenderContext context) { }

        public void Draw(RenderDrawContext context) { }

        public void Draw(RenderDrawContext drawContext, RenderOutputValidator outputValidator, Span<Texture> inputs, Texture inputDepthStencil, Texture outputTarget)
        {
            var commandList = drawContext.CommandList;
            var device = drawContext.GraphicsDevice;

            using var target = Texture.New2D(device, inputDepthStencil.Width, inputDepthStencil.Height, PixelFormat.R32_Float, TextureFlags.RenderTarget | TextureFlags.ShaderResource);
            using var spriteBatch = new SpriteBatch(device);

            using (drawContext.PushRenderTargetsAndRestore())
            {
                commandList.ResourceBarrierTransition(inputDepthStencil, BarrierLayout.ShaderResource);
                commandList.SetRenderTargetAndViewport(null, target);
                spriteBatch.Begin(drawContext.GraphicsContext, SpriteSortMode.Immediate, BlendStates.Opaque, device.SamplerStates.PointClamp, DepthStencilStates.None);
                spriteBatch.Draw(inputDepthStencil, new RectangleF(0, 0, target.Width, target.Height), Color.White);
                spriteBatch.End();
            }

            var data = target.ReadBack<float>(commandList).Wait();
            Center = data[target.Height / 2 * target.Width + target.Width / 2];
            Corner = data[0];
            Captured = true;
        }

        public void Dispose() { }
    }
}
