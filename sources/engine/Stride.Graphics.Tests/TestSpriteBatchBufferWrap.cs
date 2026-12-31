// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   A sprite batch draws more sprites than its vertex buffer holds, with a texture change every few sprites,
///   so that its buffers fill up in the middle of a draw, and again across Begin/End sessions.
/// </summary>
public class TestSpriteBatchBufferWrap : GraphicTestGameBase
{
    private const int Size = 64;

    // Not a divisor of the 4 vertices of a quad times the buffer size: some runs of one texture straddle the end of the buffer
    private const int SpritesPerTexture = 3;

    [Fact]
    public void EverySpriteIsDrawnWhenTheBuffersFillUp()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var red = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new[] { Color.Red });
            using var blue = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new[] { Color.Blue });
            using var target = Texture.New2D(device, Size, Size, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource | TextureFlags.RenderTarget);
            using var spriteBatch = new SpriteBatch(device);

            // The second session starts where the first one left the buffers, with the colors swapped
            for (int session = 0; session < 2; session++)
            {
                commandList.Clear(target, Color.Black);
                commandList.SetRenderTargetAndViewport(null, target);

                spriteBatch.Begin(game.GraphicsContext, SpriteSortMode.Deferred, BlendStates.Opaque);
                for (int i = 0; i < Size * Size; i++)
                {
                    var texture = (i / SpritesPerTexture + session) % 2 == 0 ? red : blue;
                    spriteBatch.Draw(texture, new RectangleF(i % Size, i / Size, 1, 1), Color4.White);
                }
                spriteBatch.End();

                var pixels = target.ReadBack<Color>(commandList).Wait();
                for (int i = 0; i < Size * Size; i++)
                {
                    var expected = (i / SpritesPerTexture + session) % 2 == 0 ? Color.Red : Color.Blue;
                    Assert.True(expected == pixels[i], $"Session {session}, sprite {i}: {pixels[i]} instead of {expected}");
                }
            }
        });
    }
}
