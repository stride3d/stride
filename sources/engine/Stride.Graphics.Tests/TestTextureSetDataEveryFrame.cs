// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   A Texture is in the memory of the GPU: the CPU writes it with <see cref="Texture.SetData{TData}(CommandList, TData[], int, int, ResourceRegion?)"/>
///   as often as every frame, and reads it back with a <see cref="TextureReadback"/>.
/// </summary>
public class TestTextureSetDataEveryFrame : GraphicTestGameBase
{
    [Fact]
    public void SetDataWritesATextureInGpuMemoryEveryFrame()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            using var texture = Texture.New2D(game.GraphicsDevice, 16, 16, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource | TextureFlags.RenderTarget);

            for (int i = 0; i < 3; i++)
            {
                var data = new byte[16 * 16 * 4];
                new Random(i).NextBytes(data);
                texture.SetData(commandList, data);
                Assert.Equal(data, texture.ReadBack<byte>(commandList).Wait());
            }
        });
    }
}
