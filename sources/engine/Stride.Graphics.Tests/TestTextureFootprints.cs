// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="Texture.GetCopyableFootprints"/> places the subresources one after the other in a Buffer, at offsets
///   the graphics API accepts, as <see cref="GraphicsDevice.GetCopyableFootprints"/> does for a description, and
///   <see cref="Texture.GetCopyableFootprint(int, ResourceRegion, long, TexturePlane?)"/> gives the footprint of a box of texels.
/// </summary>
public class TestTextureFootprints : GraphicTestGameBase
{
    [Fact]
    public void FootprintsFollowEachOtherAtAlignedOffsets()
    {
        PerformTest(game =>
        {
            using var texture = Texture.New2D(game.GraphicsDevice, 37, 21, mipCount: 3, PixelFormat.R32G32B32A32_Float, TextureFlags.ShaderResource, arraySize: 2);
            var footprints = new TextureFootprint[6];
            var size = texture.GetCopyableFootprints(0, footprints, baseOffset: 5);

            Assert.True(footprints[0].Offset >= 5);
            for (int i = 0; i < footprints.Length; i++)
            {
                Assert.Equal(0, footprints[i].Offset % 16);
                Assert.True(footprints[i].RowPitch >= footprints[i].RowSize);
                Assert.Equal(footprints[i], texture.GetCopyableFootprint(i, footprints[i].Offset));
                if (i > 0)
                    Assert.True(footprints[i].Offset >= footprints[i - 1].Offset + footprints[i - 1].Size);
            }
            Assert.Equal(new TextureFootprint(footprints[2].Offset, footprints[2].RowPitch, 5, 9 * 16, 9, 5, 1, PixelFormat.R32G32B32A32_Float), footprints[2]);
            Assert.Equal(footprints[^1].Offset + footprints[^1].Size - 5, size);
        });
    }

    [Fact]
    public void AnOffsetOnThePlacementAlignmentStaysWhereItIs()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var alignment = device.Features.TextureCopyPlacementAlignment;
            foreach (var format in new[] { PixelFormat.R8_UNorm, PixelFormat.R8G8B8A8_UNorm, PixelFormat.R16G16B16A16_Float, PixelFormat.R32G32B32A32_Float, PixelFormat.BC1_UNorm, PixelFormat.BC7_UNorm })
            {
                var description = TextureDescription.New2D(16, 16, mipCount: 2, format, TextureFlags.ShaderResource);
                for (var offset = 0L; offset < 4 * alignment; offset += alignment)
                {
                    Assert.Equal(offset, device.GetCopyableFootprint(in description, 0, offset).Offset);
                    Assert.Equal(offset, device.GetCopyableFootprint(in description, 1, offset).Offset);
                }
            }
        });
    }

    [Fact]
    public void ADescriptionHasTheFootprintsOfItsTexture()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            TextureDescription[] descriptions =
            [
                TextureDescription.New2D(37, 21, mipCount: 3, PixelFormat.R32G32B32A32_Float, TextureFlags.ShaderResource, arraySize: 2),
                TextureDescription.New2D(36, 20, mipCount: 4, PixelFormat.BC7_UNorm, TextureFlags.ShaderResource),
                TextureDescription.New3D(17, 9, 5, mipCount: 2, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource),
                TextureDescription.NewCube(16, mipCount: 2, PixelFormat.R16G16_Float, TextureFlags.ShaderResource),
                TextureDescription.New1D(33, PixelFormat.R8_UNorm, TextureFlags.ShaderResource, arraySize: 1),
            ];
            foreach (var description in descriptions)
            {
                // Apple GPUs may lack the block-compressed formats
                if (!device.Features[description.Format].FormatSupport.HasFlag(FormatSupport.Texture2D))
                    continue;

                using var texture = Texture.New(device, description);
                var count = description.MipLevelCount * description.ArraySize;
                var fromTexture = new TextureFootprint[count];
                var fromDescription = new TextureFootprint[count];

                Assert.Equal(texture.GetCopyableFootprints(0, fromTexture, baseOffset: 100), device.GetCopyableFootprints(description, 0, fromDescription, baseOffset: 100));
                Assert.Equal(fromTexture, fromDescription);
            }
        });
    }

    [Fact]
    public void ABoxHasTheFootprintOfItsTexels()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            using var texture = Texture.New2D(device, 37, 21, mipCount: 2, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource);
            var box = texture.GetCopyableFootprint(1, new ResourceRegion(3, 4, 0, 13, 9, 1), offset: 7);
            Assert.Equal((10, 5, 1, 40, 5), (box.Width, box.Height, box.Depth, box.RowSize, box.RowCount));
            Assert.True(box.Offset >= 7);

            // A box of the whole subresource has its footprint
            var whole = texture.GetCopyableFootprint(1, new ResourceRegion(0, 0, 0, 18, 10, 1));
            Assert.Equal(texture.GetCopyableFootprint(1), whole);

            Assert.Throws<ArgumentOutOfRangeException>(() => texture.GetCopyableFootprint(1, new ResourceRegion(10, 0, 0, 19, 10, 1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => texture.GetCopyableFootprint(0, new ResourceRegion(5, 5, 0, 5, 9, 1)));
        });
    }

    [SkippableFact]
    public void ABoxOfBlocksHasTheFootprintOfItsBlocks()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            Skip.IfNot(device.Features[PixelFormat.BC1_UNorm].FormatSupport.HasFlag(FormatSupport.Texture2D), "BC1_UNorm textures are not supported.");

            // The box starts on a block, and ends on a block or at the edge of the mip-level (18 x 10 for mip 1)
            using var compressed = Texture.New2D(device, 36, 20, mipCount: 2, PixelFormat.BC1_UNorm, TextureFlags.ShaderResource);
            var blocks = compressed.GetCopyableFootprint(0, new ResourceRegion(4, 8, 0, 12, 16, 1));
            Assert.Equal((8, 8, 16, 2), (blocks.Width, blocks.Height, blocks.RowSize, blocks.RowCount));
            var edge = compressed.GetCopyableFootprint(1, new ResourceRegion(8, 4, 0, 18, 10, 1));
            Assert.Equal((10, 6, 24, 2), (edge.Width, edge.Height, edge.RowSize, edge.RowCount));
            Assert.Throws<ArgumentException>(() => compressed.GetCopyableFootprint(0, new ResourceRegion(2, 0, 0, 8, 4, 1)));
            Assert.Throws<ArgumentException>(() => compressed.GetCopyableFootprint(0, new ResourceRegion(0, 0, 0, 6, 4, 1)));
        });
    }
}
