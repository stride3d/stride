// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core.Mathematics;
using Stride.Rendering.Images;

namespace Stride.Graphics.Tests;

public class TestLuminanceEffect : GraphicTestGameBase
{
    /// <summary>
    ///   The automatic exposure starts from the luminance of the first frame. Without it, an image starts too bright or too
    ///   dark, and adapts for some seconds.
    /// </summary>
    [Fact]
    public void TheFirstDrawMeasuresTheAverageLuminance()
    {
        const float Luminance = 8;

        PerformDrawTest((game, context) =>
        {
            using var input = Texture.New2D(game.GraphicsDevice, 64, 64, PixelFormat.R16G16B16A16_Float, TextureFlags.ShaderResource | TextureFlags.RenderTarget);
            using var output = Texture.New2D(game.GraphicsDevice, 64, 64, PixelFormat.R16_Float, TextureFlags.ShaderResource | TextureFlags.RenderTarget);
            using var effect = new LuminanceEffect();

            context.CommandList.Clear(input, new Color4(Luminance, Luminance, Luminance, 1));
            effect.SetInput(input);
            effect.SetOutput(output);
            effect.Draw(context);

            Assert.Equal(Luminance, effect.AverageLuminance, tolerance: 0.1f);
        }, takeSnapshot: false);
    }
}
