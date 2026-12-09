// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
/// A texture read back with <c>ReadBack</c>, into a span or into the array <c>Wait</c> allocates, gives the bytes it was created
/// with, also for block-compressed formats, whose rows are rows of blocks.
/// </summary>
public class TestBlockCompressedReadback : GraphicTestGameBase
{
    [SkippableTheory]
    [InlineData(PixelFormat.R8G8B8A8_UNorm, 16, 16, 2)]
    [InlineData(PixelFormat.BC1_UNorm, 16, 16, 2)]
    [InlineData(PixelFormat.BC3_UNorm, 16, 16, 2)]
    [InlineData(PixelFormat.BC7_UNorm, 16, 16, 2)]
    // Mip levels whose size is not a multiple of the block size (10x6, 5x3, 2x1, 1x1)
    [InlineData(PixelFormat.R8G8B8A8_UNorm, 18, 10, 5)]
    [InlineData(PixelFormat.BC1_UNorm, 20, 12, 5)]
    [InlineData(PixelFormat.BC3_UNorm, 20, 12, 5)]
    [InlineData(PixelFormat.BC7_UNorm, 20, 12, 5)]
    public void ReadBack(PixelFormat format, int width, int height, int mipCount)
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features[format].FormatSupport.HasFlag(FormatSupport.Texture2D), $"{format} textures are not supported.");

            const int ArraySize = 2;
            var random = new Random(1234);

            var subresources = new byte[ArraySize * mipCount][];
            var handles = new GCHandle[subresources.Length];
            var dataBoxes = new DataBox[subresources.Length];
            for (int i = 0; i < subresources.Length; i++)
            {
                var (rowPitch, slicePitch) = ComputePitch(format, width, height, mipLevel: i % mipCount);
                subresources[i] = new byte[slicePitch];
                random.NextBytes(subresources[i]);
                handles[i] = GCHandle.Alloc(subresources[i], GCHandleType.Pinned);
                dataBoxes[i] = new DataBox(handles[i].AddrOfPinnedObject(), rowPitch, slicePitch);
            }

            Texture texture;
            try
            {
                texture = Texture.New2D(device, width, height, mipCount, format, dataBoxes, TextureFlags.ShaderResource, ArraySize);
            }
            finally
            {
                foreach (var handle in handles)
                    handle.Free();
            }

            using (texture)
            {
                for (int arraySlice = 0; arraySlice < ArraySize; arraySlice++)
                for (int mipLevel = 0; mipLevel < mipCount; mipLevel++)
                {
                    var expected = subresources[arraySlice * mipCount + mipLevel];

                    var data = new byte[expected.Length];
                    texture.ReadBack<byte>(commandList, arraySlice, mipLevel).Wait(data);
                    Assert.True(expected.AsSpan().SequenceEqual(data), $"ReadBack into a span of array slice {arraySlice}, mip {mipLevel} differs.");

                    // The Wait that allocates the array sizes it from the rows of blocks of the mip-level
                    Assert.True(expected.AsSpan().SequenceEqual(texture.ReadBack<byte>(commandList, arraySlice, mipLevel).Wait()),
                                $"ReadBack<byte> of array slice {arraySlice}, mip {mipLevel} differs.");

                    var (rowPitch, _) = ComputePitch(format, width, height, mipLevel);
                    Assert.Equal(rowPitch / sizeof(uint), texture.CalculateWidth<uint>(mipLevel));
                    Assert.Equal(expected.Length / sizeof(uint), texture.CalculatePixelDataCount<uint>(mipLevel));
                }
            }
        });
    }

    private static (int RowPitch, int SlicePitch) ComputePitch(PixelFormat format, int width, int height, int mipLevel)
    {
        var mipWidth = Math.Max(1, width >> mipLevel);
        var mipHeight = Math.Max(1, height >> mipLevel);
        format.ComputePitch(mipWidth, mipHeight, out var rowPitch, out var slicePitch);
        return (rowPitch, slicePitch);
    }
}
