// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Linq;
using System.Runtime.InteropServices;

using Xunit;

using Stride.Core.Mathematics;

#if STRIDE_GRAPHICS_API_VULKAN
using Vortice.Vulkan;
#endif

namespace Stride.Graphics.Tests;

/// <summary>
///   The uploads a frame needs, too large for the graphics queue, run on a second copy queue when the device has one,
///   so that they don't wait behind the background uploads of streaming.
/// </summary>
public class TestUrgentCopyQueue : BackendTestGameBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheUrgentCopyQueueIsASecondCopyQueueWhereTheDeviceHasOne(bool useCopyQueue)
    {
        var previous = GraphicsDevice.UseCopyQueue;
        GraphicsDevice.UseCopyQueue = useCopyQueue;
        try
        {
            PerformTest(game =>
            {
                var device = game.GraphicsDevice;
                var uploader = device.Uploader;

                if (device.CopyQueue == device.GraphicsQueue)
                {
                    // No copy queue: everything is on the graphics queue
                    Assert.Same(device.GraphicsQueue, device.UrgentCopyQueue);
                    Assert.Same(uploader.GraphicsLane, uploader.CopyLane);
                }
                else
                {
                    Assert.Equal(HasSecondCopyQueue(device), device.UrgentCopyQueue != device.CopyQueue);
                    Assert.NotSame(device.GraphicsQueue, device.UrgentCopyQueue);
#if STRIDE_GRAPHICS_API_VULKAN
                    // The same family: the uploads need no other ownership transfer
                    Assert.Equal(device.CopyQueue.FamilyIndex, device.UrgentCopyQueue.FamilyIndex);
#endif
                }

                Assert.Same(device.UrgentCopyQueue, uploader.CopyLane.Queue);
                Assert.Same(device.CopyQueue, uploader.BackgroundLane.Queue);
            });
        }
        finally
        {
            GraphicsDevice.UseCopyQueue = previous;
        }
    }

    [Fact]
    public void AnUrgentUploadCompletesWhileBackgroundPiecesWait()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            device.UploadBudget = 1;

            // A background upload whose pieces go one at a time, each after the previous one completed
            const int Size = 1024;
            var pixels = Enumerable.Range(0, Size * Size).Select(i => new Color((byte) i, (byte) (i >> 8), 0, 255)).ToArray();
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            Texture background;
            try
            {
                var description = TextureDescription.New2D(Size, Size, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource);
                background = Texture.New(device, description, new TextureViewDescription(), [new DataBox(handle.AddrOfPinnedObject(), Size * 4, Size * Size * 4)], UploadUrgency.Background);
            }
            finally
            {
                handle.Free();
            }
            using var _ = background;

            var values = Enumerable.Range(0, 1 << 20).ToArray();
            using var urgent = Buffer.Structured.New(device, values, unorderedAccess: true);
            device.Uploader.Submit();

            Assert.Same(device.UrgentCopyQueue.Fence, urgent.WriteSyncPoint.Fence);
            Assert.True(urgent.WriteSyncPoint.Wait(30_000), "The urgent upload did not complete.");
            Assert.True(device.Uploader.BackgroundLane.HasPending);

            Assert.Equal(values, urgent.ReadBack<int>(game.GraphicsContext.CommandList).Wait());
            Assert.Equal(pixels, background.ReadBack<Color>(game.GraphicsContext.CommandList).Wait());
        });
    }

    // D3D12 creates as many copy queues as asked; Vulkan has a second one only in a family with two queues
    private static unsafe bool HasSecondCopyQueue(GraphicsDevice device)
    {
#if STRIDE_GRAPHICS_API_VULKAN
        device.NativeInstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device.NativePhysicalDevice, out uint familyCount);
        Span<VkQueueFamilyProperties> families = stackalloc VkQueueFamilyProperties[(int) familyCount];
        device.NativeInstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device.NativePhysicalDevice, families);
        return families[(int) device.CopyQueue.FamilyIndex].queueCount > 1;
#else
        return true;
#endif
    }
}

#endif
