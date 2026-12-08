// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

using Stride.Graphics.Regression;

using static Stride.Graphics.Tests.TestTextureBufferCopies;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="CommandList.CopyTextureToBuffer"/> and <see cref="CommandList.CopyBufferToTexture"/> copy a box of texels
///   of a subresource at the footprint of <see cref="Texture.GetCopyableFootprint(int, ResourceRegion, long)"/>, such as
///   the glyphs of an atlas written into <see cref="CommandList.AllocateTransient"/> memory.
/// </summary>
public class TestTextureRegionCopies : GraphicTestGameBase
{
    // Mip 0 is 36 x 20, mip 1 is 18 x 10: the box of mip 1 ends at its edge, which isn't on a block of 4
    private static readonly ResourceRegion Box0 = new(4, 8, 0, 20, 16, 1);
    private static readonly ResourceRegion Box1 = new(8, 4, 0, 18, 10, 1);

    [SkippableTheory]
    [InlineData(PixelFormat.R8G8B8A8_UNorm)]
    [InlineData(PixelFormat.R32_Float)]
    [InlineData(PixelFormat.BC1_UNorm)]
    [InlineData(PixelFormat.BC7_UNorm)]
    public void BoxesOfTexelsGoToAndFromBuffers(PixelFormat format)
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.If(GraphicsDevice.Platform == GraphicsPlatform.Direct3D11, "Direct3D 11 can't copy between Textures and Buffers yet.");
            Skip.IfNot(device.Features[format].FormatSupport.HasFlag(FormatSupport.Texture2D), $"{format} textures are not supported.");

            using var source = Texture.New2D(device, 36, 20, mipCount: 2, format, TextureFlags.ShaderResource);
            using var destination = Texture.New2D(device, 36, 20, mipCount: 2, format, TextureFlags.ShaderResource);
            var texels = new byte[2][];
            for (int mip = 0; mip < 2; mip++)
            {
                var whole = source.GetCopyableFootprint(mip);
                texels[mip] = RandomBytes((int) whole.TightSize, seed: 30 + mip);
                source.SetData(commandList, texels[mip], mipLevel: mip);
                destination.SetData(commandList, new byte[whole.TightSize], mipLevel: mip);
            }

            foreach (var (mip, box) in new[] { (0, Box0), (1, Box1) })
            {
                var whole = source.GetCopyableFootprint(mip);
                var expected = BoxRows(texels[mip], whole, box);

                // Out of the Texture into a read-back Buffer
                var footprint = source.GetCopyableFootprint(mip, box);
                using var readback = Buffer.New(device, checked((int) (footprint.Offset + footprint.Size)), BufferFlags.None, CpuAccess.Read);
                Assert.Equal(footprint, commandList.CopyTextureToBuffer(source, mip, readback, footprint.Offset, box));
                Assert.Equal(expected, TightRows(readback.GetData<byte>(commandList), footprint));

                // From transient memory into the other Texture
                var allocation = commandList.AllocateTransient(checked((int) footprint.Size), alignment: device.Features.TextureCopyPlacementAlignment);
                var placed = destination.GetCopyableFootprint(mip, box, allocation.Offset);
                Assert.Equal(allocation.Offset, placed.Offset);
                var memory = allocation.AsSpan<byte>();
                for (int row = 0; row < placed.RowCount; row++)
                    expected.AsSpan(row * placed.RowSize, placed.RowSize).CopyTo(memory[(row * placed.RowPitch)..]);
                commandList.CopyBufferToTexture(allocation.Buffer, placed.Offset, destination, mip, box);

                var written = new byte[whole.TightSize];
                PutBoxRows(written, whole, box, expected);
                var result = new byte[whole.TightSize];
                destination.GetData(commandList, result, mipLevel: mip);
                Assert.Equal(written, result);
            }
        });
    }

    // The rows of a box in tight subresource data, as rows of texels or of blocks
    private static byte[] BoxRows(byte[] subresource, TextureFootprint whole, ResourceRegion box)
    {
        var (blockWidth, blockHeight, blockSize) = Block(whole.Format);
        var rowSize = (box.Width + blockWidth - 1) / blockWidth * blockSize;
        var rowCount = (box.Height + blockHeight - 1) / blockHeight;
        var rows = new byte[rowSize * rowCount];
        for (int row = 0; row < rowCount; row++)
            subresource.AsSpan((box.Top / blockHeight + row) * whole.RowSize + box.Left / blockWidth * blockSize, rowSize).CopyTo(rows.AsSpan(row * rowSize));
        return rows;
    }

    private static void PutBoxRows(byte[] subresource, TextureFootprint whole, ResourceRegion box, byte[] rows)
    {
        var (blockWidth, blockHeight, blockSize) = Block(whole.Format);
        var rowSize = (box.Width + blockWidth - 1) / blockWidth * blockSize;
        for (int row = 0; row < rows.Length / rowSize; row++)
            rows.AsSpan(row * rowSize, rowSize).CopyTo(subresource.AsSpan((box.Top / blockHeight + row) * whole.RowSize + box.Left / blockWidth * blockSize));
    }

    private static byte[] TightRows(byte[] buffer, TextureFootprint footprint)
    {
        var rows = new byte[footprint.TightSize];
        for (int row = 0; row < footprint.RowCount * footprint.Depth; row++)
            buffer.AsSpan((int) footprint.Offset + row * footprint.RowPitch, footprint.RowSize).CopyTo(rows.AsSpan(row * footprint.RowSize));
        return rows;
    }

    private static (int Width, int Height, int Size) Block(PixelFormat format)
        => format.IsCompressed ? (format.BlockWidth, format.BlockHeight, format.BlockSize) : (1, 1, format.SizeInBytes);
}
