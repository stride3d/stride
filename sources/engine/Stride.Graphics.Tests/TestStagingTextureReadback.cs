// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;

#if STRIDE_GRAPHICS_API_VULKAN
using Vortice.Vulkan;
#endif
using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
/// A texture read back through a staging texture, or through the <c>GetData</c> overload that allocates the array, gives
/// the bytes it was created with, also for block-compressed formats, whose rows are rows of blocks.
/// </summary>
public class TestStagingTextureReadback : GraphicTestGameBase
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
    public void ReadBackThroughStagingTexture(PixelFormat format, int width, int height, int mipCount)
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(IsTexture2DSupported(device, format), $"{format} textures are not supported.");

            const int ArraySize = 2;
            var random = new Random(1234);

            var subresources = new byte[ArraySize * mipCount][];
            var handles = new GCHandle[subresources.Length];
            var dataBoxes = new DataBox[subresources.Length];
            for (int i = 0; i < subresources.Length; i++)
            {
                var (rowPitch, slicePitch, _) = ComputePitch(format, width, height, mipLevel: i % mipCount);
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
            using (var staging = texture.ToStaging())
            {
                for (int arraySlice = 0; arraySlice < ArraySize; arraySlice++)
                for (int mipLevel = 0; mipLevel < mipCount; mipLevel++)
                {
                    var expected = subresources[arraySlice * mipCount + mipLevel];

                    // GetData copies the whole texture to the staging texture, then reads one subresource of it
                    var data = new byte[expected.Length];
                    texture.GetData(commandList, staging, data.AsSpan(), arraySlice, mipLevel);
                    Assert.True(expected.AsSpan().SequenceEqual(data), $"GetData of array slice {arraySlice}, mip {mipLevel} differs.");

                    Assert.True(expected.AsSpan().SequenceEqual(ReadMapped(commandList, staging, format, width, height, arraySlice, mipLevel)),
                                $"The mapped staging texture of array slice {arraySlice}, mip {mipLevel} differs.");

                    // The overload that allocates the array sizes it from the rows of blocks of the mip-level
                    Assert.True(expected.AsSpan().SequenceEqual(texture.GetData<byte>(commandList, arraySlice, mipLevel)),
                                $"GetData<byte> of array slice {arraySlice}, mip {mipLevel} differs.");

                    var (rowPitch, _, _) = ComputePitch(format, width, height, mipLevel);
                    Assert.Equal(rowPitch / sizeof(uint), texture.CalculateWidth<uint>(mipLevel));
                    Assert.Equal(expected.Length / sizeof(uint), texture.CalculatePixelDataCount<uint>(mipLevel));
                }
            }
        });
    }

    private static unsafe byte[] ReadMapped(CommandList commandList, Texture staging, PixelFormat format, int width, int height, int arraySlice, int mipLevel)
    {
        var (rowPitch, slicePitch, rowCount) = ComputePitch(format, width, height, mipLevel);
        var data = new byte[slicePitch];

        var mapped = commandList.MapSubResource(staging, staging.GetSubResourceIndex(arraySlice, mipLevel), MapMode.Read);
        try
        {
            var box = mapped.DataBox;
            Assert.True(box.RowPitch >= rowPitch, $"Row pitch {box.RowPitch} is less than a row of {rowPitch} bytes.");

            for (int row = 0; row < rowCount; row++)
                new ReadOnlySpan<byte>((byte*) box.DataPointer + row * box.RowPitch, rowPitch).CopyTo(data.AsSpan(row * rowPitch));
        }
        finally
        {
            commandList.UnmapSubResource(mapped);
        }

        return data;
    }

    private static (int RowPitch, int SlicePitch, int RowCount) ComputePitch(PixelFormat format, int width, int height, int mipLevel)
    {
        var mipWidth = Math.Max(1, width >> mipLevel);
        var mipHeight = Math.Max(1, height >> mipLevel);
        format.ComputePitch(mipWidth, mipHeight, out var rowPitch, out var slicePitch);
        return (rowPitch, slicePitch, slicePitch / rowPitch);
    }

    // The Vulkan device of 4.4 reports no format support: ask the physical device whether it samples the format
    private static bool IsTexture2DSupported(GraphicsDevice device, PixelFormat format)
    {
#if STRIDE_GRAPHICS_API_VULKAN
        device.NativeInstanceApi.vkGetPhysicalDeviceFormatProperties(device.NativePhysicalDevice, VulkanConvertExtensions.ConvertPixelFormat(format), out var properties);
        return (properties.optimalTilingFeatures & VkFormatFeatureFlags.SampledImage) != 0;
#else
        return device.Features[format].FormatSupport.HasFlag(FormatSupport.Texture2D);
#endif
    }
}
