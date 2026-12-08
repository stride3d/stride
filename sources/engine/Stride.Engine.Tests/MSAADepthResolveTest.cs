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

namespace Stride.Engine.Tests;

/// <summary>
/// Checks that <see cref="MSAAResolver"/> keeps the smallest or the largest sample of a multisampled depth buffer.
/// </summary>
public class MSAADepthResolveTest : EngineTestBase
{
    private const int Size = 8;
    private const float BackgroundDepth = 0.25f;
    private const float SpriteDepth = 0.75f;
    private const int EdgeColumn = 4;

    private float[] minDepth;
    private float[] maxDepth;

    public MSAADepthResolveTest()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        GraphicsDeviceManager.PreferredDepthStencilFormat = PixelFormat.D32_Float;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(2, () =>
        {
            using var multisampled = Texture.New2D(GraphicsDevice, Size, Size, MipMapCount.One, PixelFormat.D32_Float, textureData: null,
                TextureFlags.DepthStencil | TextureFlags.ShaderResource, multisampleCount: MultisampleCount.X4);
            DrawDepth(multisampled);

            minDepth = Resolve(multisampled, MSAAResolver.DepthResolveFunction.Min);
            maxDepth = Resolve(multisampled, MSAAResolver.DepthResolveFunction.Max);
        });
    }

    /// <summary>
    /// Clears the depth to <see cref="BackgroundDepth"/>, then covers the columns left of the middle of <see cref="EdgeColumn"/> with <see cref="SpriteDepth"/>.
    /// </summary>
    private void DrawDepth(Texture multisampled)
    {
        var commandList = GraphicsContext.CommandList;
        var presenter = GraphicsDevice.Presenter;

        // The sprite shader writes a color: the render target keeps the validation layer quiet, its content is not used
        using var colorTarget = Texture.New2D(GraphicsDevice, Size, Size, MipMapCount.One, PixelFormat.R8G8B8A8_UNorm, textureData: null,
            TextureFlags.RenderTarget, multisampleCount: MultisampleCount.X4);
        commandList.ResourceBarrierTransition(multisampled, BarrierLayout.DepthStencilWrite);
        commandList.ResourceBarrierTransition(colorTarget, BarrierLayout.RenderTarget);
        commandList.SetRenderTargetAndViewport(multisampled, colorTarget);
        commandList.Clear(multisampled, DepthStencilClearOptions.DepthBuffer, BackgroundDepth);

        using var spriteBatch = new SpriteBatch(GraphicsDevice) { VirtualResolution = new Vector3(Size, Size, 1) };
        var depthStencilState = new DepthStencilStateDescription(true, true) { DepthBufferFunction = CompareFunction.Always };
        spriteBatch.Begin(GraphicsContext, SpriteSortMode.Immediate, BlendStates.Opaque, GraphicsDevice.SamplerStates.PointClamp, depthStencilState);
        spriteBatch.Draw(GraphicsDevice.GetSharedWhiteTexture(), new RectangleF(0, 0, EdgeColumn + 0.5f, Size), null, Color.White, 0, Vector2.Zero, layerDepth: -SpriteDepth + 0.5f);
        spriteBatch.End();

        commandList.SetRenderTargetAndViewport(presenter.DepthStencilBuffer, presenter.BackBuffer);
    }

    private float[] Resolve(Texture multisampled, MSAAResolver.DepthResolveFunction function)
    {
        var commandList = GraphicsContext.CommandList;
        var presenter = GraphicsDevice.Presenter;
        var renderContext = RenderContext.GetShared(Services);
        var drawContext = new RenderDrawContext(Services, renderContext, GraphicsContext);

        using var resolver = new MSAAResolver { DepthResolve = function };
        resolver.Initialize(renderContext);
        using var resolved = Texture.New2D(GraphicsDevice, Size, Size, PixelFormat.D32_Float, TextureFlags.DepthStencil | TextureFlags.ShaderResource);
        commandList.ResourceBarrierTransition(multisampled, BarrierLayout.ShaderResource);
        resolver.Resolve(drawContext, multisampled, resolved);

        // Reading a depth-stencil texture directly is not possible on every graphics API: copy it to a float color target
        using var target = Texture.New2D(GraphicsDevice, Size, Size, PixelFormat.R32_Float, TextureFlags.RenderTarget | TextureFlags.ShaderResource);
        using var spriteBatch = new SpriteBatch(GraphicsDevice);
        commandList.ResourceBarrierTransition(resolved, BarrierLayout.ShaderResource);
        commandList.SetRenderTargetAndViewport(null, target);
        spriteBatch.Begin(GraphicsContext, SpriteSortMode.Immediate, BlendStates.Opaque, GraphicsDevice.SamplerStates.PointClamp, DepthStencilStates.None);
        spriteBatch.Draw(resolved, new RectangleF(0, 0, Size, Size), Color.White);
        spriteBatch.End();
        var data = target.GetData<float>(commandList);

        commandList.ResourceBarrierTransition(resolved, BarrierLayout.DepthStencilWrite);
        commandList.SetRenderTargetAndViewport(presenter.DepthStencilBuffer, presenter.BackBuffer);
        return data;
    }

    [Fact]
    public void MinKeepsTheSmallestSampleAndMaxTheLargest()
    {
        RunGameTest(this);

        Assert.NotNull(minDepth);
        Assert.NotNull(maxDepth);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var min = minDepth[y * Size + x];
                var max = maxDepth[y * Size + x];
                if (x < EdgeColumn)
                {
                    Assert.Equal(SpriteDepth, min, 1e-4f);
                    Assert.Equal(SpriteDepth, max, 1e-4f);
                }
                else if (x == EdgeColumn)
                {
                    Assert.Equal(BackgroundDepth, min, 1e-4f);
                    Assert.Equal(SpriteDepth, max, 1e-4f);
                }
                else
                {
                    Assert.Equal(BackgroundDepth, min, 1e-4f);
                    Assert.Equal(BackgroundDepth, max, 1e-4f);
                }
            }
        }
    }
}
