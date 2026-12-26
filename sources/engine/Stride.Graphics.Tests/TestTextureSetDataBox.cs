// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

using Stride.Graphics.Regression;

using static Stride.Graphics.Tests.TestTextureBufferCopies;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="Texture.SetData(CommandList, DataBox, int, int, ResourceRegion?)"/> writes texels whose rows and slices
///   are padded, such as decoded video frames.
/// </summary>
public class TestTextureSetDataBox : GraphicTestGameBase
{
    [Fact]
    public void PaddedRowsGoIntoTheWholeSubresource()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            const int Width = 37, Height = 21, RowPitch = Width * 4 + 28;
            var texels = RandomBytes(Width * Height * 4, seed: 21);
            var padded = Pad(texels, Width * 4, Height, depth: 1, RowPitch, RowPitch * Height);
            using var texture = Texture.New2D(game.GraphicsDevice, Width, Height, PixelFormat.R8G8B8A8_UNorm);

            Write(texture, commandList, padded, RowPitch, RowPitch * Height);

            Assert.Equal(texels, texture.ReadBack<byte>(commandList).Wait());
        });
    }

    [Fact]
    public void PaddedRowsGoIntoARegionOfAMipOfAnArraySlice()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            using var texture = Texture.New2D(game.GraphicsDevice, 32, 32, mipCount: 2, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource, arraySize: 2);
            texture.SetData(commandList, new byte[16 * 16 * 4], arrayIndex: 1, mipLevel: 1);

            // 5 x 3 texels at (4, 6) of mip 1 of slice 1, rows 64 bytes apart
            const int RowPitch = 64;
            var texels = RandomBytes(5 * 3 * 4, seed: 22);
            var padded = Pad(texels, 5 * 4, 3, depth: 1, RowPitch, RowPitch * 3);
            Write(texture, commandList, padded, RowPitch, RowPitch * 3, arrayIndex: 1, mipLevel: 1, new ResourceRegion(4, 6, 0, 9, 9, 1));

            var expected = new byte[16 * 16 * 4];
            for (int row = 0; row < 3; row++)
                texels.AsSpan(row * 5 * 4, 5 * 4).CopyTo(expected.AsSpan(((6 + row) * 16 + 4) * 4));
            Assert.Equal(expected, texture.ReadBack<byte>(commandList, arrayIndex: 1, mipLevel: 1).Wait());
        });
    }

    [Fact]
    public void PaddedSlicesGoIntoA3DTexture()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            const int Width = 6, Height = 5, Depth = 3, RowPitch = 32, SlicePitch = RowPitch * (Height + 2);
            var texels = RandomBytes(Width * Height * Depth * 4, seed: 23);
            var padded = Pad(texels, Width * 4, Height, Depth, RowPitch, SlicePitch);
            using var texture = Texture.New3D(game.GraphicsDevice, Width, Height, Depth, PixelFormat.R8G8B8A8_UNorm);

            Write(texture, commandList, padded, RowPitch, SlicePitch);

            Assert.Equal(texels, texture.ReadBack<byte>(commandList).Wait());
        });
    }

    [Fact]
    public void APitchSmallerThanARowThrows()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            using var texture = Texture.New2D(game.GraphicsDevice, 8, 8, PixelFormat.R8G8B8A8_UNorm);
            var texels = new byte[8 * 8 * 4];

            Assert.Throws<ArgumentException>(() => Write(texture, commandList, texels, rowPitch: 8 * 4 - 4, 8 * 8 * 4));
            Assert.Throws<ArgumentOutOfRangeException>(() => Write(texture, commandList, texels, 8 * 4, 8 * 8 * 4, region: new ResourceRegion(4, 0, 0, 12, 8, 1)));
        });
    }

    private static unsafe void Write(Texture texture, CommandList commandList, byte[] data, int rowPitch, int slicePitch, int arrayIndex = 0, int mipLevel = 0, ResourceRegion? region = null)
    {
        fixed (byte* pointer = data)
            texture.SetData(commandList, new DataBox((nint) pointer, rowPitch, slicePitch), arrayIndex, mipLevel, region);
    }

    // Lays out tight rows with the given pitches, filling the padding with a byte the Texture must not receive
    private static byte[] Pad(byte[] tight, int rowSize, int rowCount, int depth, int rowPitch, int slicePitch)
    {
        var padded = new byte[slicePitch * depth];
        padded.AsSpan().Fill(0xCD);
        for (int slice = 0; slice < depth; slice++)
            for (int row = 0; row < rowCount; row++)
                tight.AsSpan((slice * rowCount + row) * rowSize, rowSize).CopyTo(padded.AsSpan(slice * slicePitch + row * rowPitch));
        return padded;
    }
}
