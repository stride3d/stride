// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11

using System;
using System.Linq;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Direct3D 11, the staging Textures a Read Buffer holds for copies of Textures into it stay bounded when the
///   copies are many and the Buffer is rarely read.
/// </summary>
public class TestTextureCopyStagings : BackendTestGameBase
{
    [Fact]
    public void ACopyRepeatedIntoTheSamePlaceReusesItsStagingTexture()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var texture = Texture.New2D(device, 16, 16, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource);
            var footprint = texture.GetCopyableFootprint(0);
            using var buffer = Buffer.New(device, (int) footprint.Size, BufferFlags.None, CpuAccess.Read);

            // Each copy overwrites the one before it, which no CPU access read
            byte[] last = null;
            for (var copy = 0; copy < 20; copy++)
            {
                last = Enumerable.Repeat((byte) copy, 16 * 16 * 4).ToArray();
                texture.SetData(commandList, last);
                commandList.CopyTextureToBuffer(texture, 0, buffer, footprint.Offset);
            }

            Assert.Equal(1, buffer.TextureCopyStagingCount);
            var bytes = buffer.ReadBack<byte>(commandList).Wait();
            for (var row = 0; row < footprint.RowCount; row++)
                Assert.Equal(last.AsSpan(row * footprint.RowSize, footprint.RowSize), bytes.AsSpan((int) (footprint.Offset + row * footprint.RowPitch), footprint.RowSize));
        });
    }

    [Fact]
    public void CopiesOfManySizesKeepFewStagingTexturesOnceRead()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var texture = Texture.New2D(device, 64, 64, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource);
            using var buffer = Buffer.New(device, (int) texture.GetCopyableFootprint(0).Size, BufferFlags.None, CpuAccess.Read);

            // A region of another size each time: a staging Texture each, until the Buffer is read
            for (var size = 1; size <= 12; size++)
            {
                var region = new ResourceRegion(0, 0, 0, size, size, 1);
                commandList.CopyTextureToBuffer(texture, 0, buffer, 0, region);
            }
            buffer.ReadBack<byte>(commandList).Wait();

            Assert.InRange(buffer.TextureCopyStagingCount, 1, 4);
        });
    }
}

#endif
