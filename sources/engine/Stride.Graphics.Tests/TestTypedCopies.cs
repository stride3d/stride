// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;

using Xunit;

using Stride.Core.Mathematics;

using Stride.Graphics.Regression;

using static Stride.Graphics.Tests.TestTextureBufferCopies;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="CommandList.CopyBuffer"/> and <see cref="CommandList.CopyTexture"/> copy a range of bytes or a box of
///   texels, and <see cref="CommandList.AllocateTransient"/> memory goes straight into a Texture with
///   <see cref="CommandList.CopyBufferToTexture"/>.
/// </summary>
public class TestTypedCopies : GraphicTestGameBase
{
    [Fact]
    public void CopyBufferCopiesARangeBetweenBuffers()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var values = Enumerable.Range(0, 64).ToArray();
            using var source = Buffer.New(device, values, BufferFlags.VertexBuffer, CpuAccess.None);
            using var middle = Buffer.New(device, new int[8], BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = Buffer.New(device, 64 * sizeof(int), BufferFlags.None, CpuAccess.Read);

            commandList.CopyBuffer(source, 16 * sizeof(int), middle, 0, 8 * sizeof(int));
            commandList.CopyBuffer(source, 0, readback, 0, 64 * sizeof(int));
            commandList.CopyBuffer(middle, 0, readback, 32 * sizeof(int), 8 * sizeof(int));

            var expected = values.ToArray();
            Array.Copy(values, 16, expected, 32, 8);
            Assert.Equal(expected, readback.GetData<int>(commandList));

            Assert.Throws<ArgumentException>(() => commandList.CopyBuffer(readback, 0, middle, 0, sizeof(int)));
            Assert.Throws<ArgumentException>(() => commandList.CopyBuffer(source, 60 * sizeof(int), middle, 0, 8 * sizeof(int)));
        });
    }

    [Fact]
    public void CopyTextureCopiesABoxToAnOffsetInAnotherSubresource()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var texels = RandomBytes(8 * 8 * 4, seed: 11);
            using var source = Texture.New2D(device, 8, 8, PixelFormat.R8G8B8A8_UNorm, texels);
            using var destination = Texture.New2D(device, 8, 8, mipCount: 2, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource, arraySize: 2);
            destination.SetData(commandList, new byte[8 * 8 * 4], arrayIndex: 1, mipLevel: 0);

            // Texels 2..5 of rows 1..3 go to texels 1..4 of rows 3..5 of array slice 1
            var box = ResourceRegion.FromOriginSize(2, 1, 0, 4, 3, 1);
            Assert.Equal(new ResourceRegion(2, 1, 0, 6, 4, 1), box);
            Assert.Equal((new Int3(2, 1, 0), new Int3(4, 3, 1)), (box.Origin, box.Size));
            commandList.CopyTexture(source, 0, box, destination, destination.GetSubResourceIndex(1, 0), dstX: 1, dstY: 3);

            var result = destination.GetData<byte>(commandList, arrayIndex: 1, mipLevel: 0);
            var expected = new byte[8 * 8 * 4];
            for (int row = 0; row < 3; row++)
                texels.AsSpan(((1 + row) * 8 + 2) * 4, 4 * 4).CopyTo(expected.AsSpan(((3 + row) * 8 + 1) * 4));
            Assert.Equal(expected, result);
        });
    }

    [SkippableFact]
    public void TransientMemoryGoesStraightIntoATexture()
    {
        PerformTest(game =>
        {
            Skip.If(GraphicsDevice.Platform == GraphicsPlatform.Direct3D11, "Direct3D 11 can't copy between Textures and Buffers yet.");
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var texels = RandomBytes(37 * 21 * 4, seed: 12);
            using var texture = Texture.New2D(device, 37, 21, PixelFormat.R8G8B8A8_UNorm);

            // The placement alignment of the device places a footprint at the start of the allocation
            var size = texture.GetCopyableFootprint(0).Size;
            var allocation = commandList.AllocateTransient(checked((int) size), alignment: device.Features.TextureCopyPlacementAlignment);
            var footprint = texture.GetCopyableFootprint(0, allocation.Offset);
            Assert.Equal(allocation.Offset, footprint.Offset);

            var memory = allocation.AsSpan<byte>();
            for (int row = 0; row < footprint.RowCount; row++)
                texels.AsSpan(row * footprint.RowSize, footprint.RowSize).CopyTo(memory[(row * footprint.RowPitch)..]);
            Assert.Equal(footprint, commandList.CopyBufferToTexture(allocation.Buffer, allocation.Offset, texture, 0));

            Assert.Equal(texels, texture.GetData<byte>(commandList));
        });
    }
}
