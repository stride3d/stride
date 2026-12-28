// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   Reading a Texture back flushes the Command List on Direct3D 12 and Vulkan: the draws recorded after it
///   still use the state bound before it.
/// </summary>
public class TestCommandListFlush : GraphicTestGameBase
{
    [Fact]
    public void DrawsAfterAReadBackKeepTheBoundState()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var red = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new[] { Color.Red });
            using var blue = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new[] { Color.Blue });
            using var target = Texture.New2D(device, 2, 1, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource | TextureFlags.RenderTarget);
            using var spriteBatch = new SpriteBatch(device);

            commandList.Clear(target, Color.Black);
            commandList.SetRenderTargetAndViewport(null, target);

            // Immediate: Begin binds the pipeline state and the index buffer once for the whole session
            spriteBatch.Begin(game.GraphicsContext, SpriteSortMode.Immediate, BlendStates.Opaque);
            spriteBatch.Draw(red, new RectangleF(0, 0, 1, 1), Color4.White);
            Assert.Equal(Color.Blue, blue.ReadBack<Color>(commandList).Wait()[0]);
            spriteBatch.Draw(blue, new RectangleF(1, 0, 1, 1), Color4.White);
            spriteBatch.End();

            var pixels = target.ReadBack<Color>(commandList).Wait();
            Assert.Equal(Color.Red, pixels[0]);
            Assert.Equal(Color.Blue, pixels[1]);
        });
    }
}
