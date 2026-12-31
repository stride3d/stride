// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   The initial data of the resources is uploaded on a copy queue when the device has one, else on the graphics queue,
///   and the first submission of the graphics queue that uses a resource sees its data.
/// </summary>
public class TestResourceUploads : BackendTestGameBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFirstSubmissionThatUsesAResourceSeesItsData(bool useCopyQueue)
    {
        var previous = GraphicsDevice.UseCopyQueue;
        GraphicsDevice.UseCopyQueue = useCopyQueue;
        try
        {
            var game = new TestResourceUploads();
            game.FrameGameSystem.IsUnitTestFeeding = true;
            game.FrameGameSystem.Draw(0, () =>
            {
                var device = game.GraphicsDevice;
                var commandList = game.GraphicsContext.CommandList;

                if (!useCopyQueue)
                    Assert.Same(device.GraphicsQueue, device.CopyQueue);
                else
                    Assert.Equal(HasCopyQueue(device), device.CopyQueue != device.GraphicsQueue);

                var pixels = Enumerable.Range(0, 32 * 32).Select(i => new Color((byte) i, (byte) (i >> 8), (byte) (i * 7), 255)).ToArray();
                using var texture = Texture.New2D(device, 32, 32, PixelFormat.R8G8B8A8_UNorm, pixels);
                var values = Enumerable.Range(0, 256).ToArray();
                using var buffer = Buffer.Structured.New(device, values, unorderedAccess: true);

                // Until a submission that uses them, the graphics queue doesn't take the uploads over
                Assert.NotNull(texture.PendingUpload);
                Assert.NotNull(buffer.PendingUpload);

                Assert.Equal(pixels, texture.ReadBack<Color>(commandList).Wait());
                Assert.Null(texture.PendingUpload);

                Assert.Equal(values, buffer.ReadBack<int>(commandList).Wait());
                Assert.Null(buffer.PendingUpload);
            });

            RunGameTest(game);
        }
        finally
        {
            GraphicsDevice.UseCopyQueue = previous;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void AResourceDestroyedBeforeItsUploadIsTakenOverIsReleasedAfterIt(bool useCopyQueue)
    {
        var previous = GraphicsDevice.UseCopyQueue;
        GraphicsDevice.UseCopyQueue = useCopyQueue;
        // Each destroyed resource with its upload and the frame it was destroyed in; on Direct3D 12, with a reference of
        // the test to its native resource
        var destroyed = new List<(PendingUpload Upload, ulong Frame, nint Native)>();
        var released = 0;
        try
        {
            var game = new TestResourceUploads();
            game.FrameGameSystem.IsUnitTestFeeding = true;
            for (var frame = 0; frame < 8; frame++)
            {
                game.FrameGameSystem.Draw(frame, () =>
                {
                    var device = game.GraphicsDevice;
                    released += CountReleased(device, destroyed);

                    var pixels = new Color[256 * 256];
                    for (var i = 0; i < 8; i++)
                    {
                        var texture = Texture.New2D(device, 256, 256, PixelFormat.R8G8B8A8_UNorm, pixels);
                        var buffer = Buffer.Vertex.New(device, new byte[64 * 1024]);
                        foreach (var resource in new GraphicsResource[] { texture, buffer })
                        {
                            Assert.NotNull(resource.PendingUpload);
                            destroyed.Add((resource.PendingUpload, device.Frames.CurrentFrame, AddNativeReference(resource)));
                        }
                        texture.Dispose();
                        buffer.Dispose();
                    }

                    // The native resources wait for the end of their frame. An upload is orphaned, or, on the graphics queue,
                    // taken over by the submission of its batch, which the Dispose of another resource of the batch made
                    Assert.All(destroyed, entry => Assert.True(Volatile.Read(ref entry.Upload.IsOrphaned) || entry.Upload.IsTakenOver));
                    Assert.Contains(destroyed, entry => Volatile.Read(ref entry.Upload.IsOrphaned));
#if STRIDE_GRAPHICS_API_DIRECT3D12
                    Assert.All(destroyed, entry => Assert.True(ReferenceCount(entry.Native) > 1));
#else
                    Assert.True(device.PendingNativeResourceCount >= 16);
#endif
                });
            }

            RunGameTest(game);
            Assert.True(released > 0, "No native resource was released while the game ran.");
        }
        finally
        {
            GraphicsDevice.UseCopyQueue = previous;
#if STRIDE_GRAPHICS_API_DIRECT3D12
            foreach (var entry in destroyed)
                ((Silk.NET.Direct3D12.ID3D12Resource*) entry.Native)->Release();
#endif
        }
    }

    // A native resource is released once the frame it was destroyed in completes: by then, its upload has completed too
    private static unsafe int CountReleased(GraphicsDevice device, List<(PendingUpload Upload, ulong Frame, nint Native)> destroyed)
    {
        return destroyed.RemoveAll(entry =>
        {
            if (!device.Frames.IsCompleted(entry.Frame))
                return false;
            Assert.True(entry.Upload.IsSubmitted);
            Assert.True(entry.Upload.SyncPoint.IsCompleted);
#if STRIDE_GRAPHICS_API_DIRECT3D12
            ((Silk.NET.Direct3D12.ID3D12Resource*) entry.Native)->Release();
#endif
            return true;
        });
    }

#if STRIDE_GRAPHICS_API_DIRECT3D12
    private static unsafe nint AddNativeReference(GraphicsResource resource)
    {
        var native = resource.NativeResource.Handle;
        native->AddRef();
        return (nint) native;
    }

    // The references to a native resource, the one of the test included
    private static unsafe uint ReferenceCount(nint native)
    {
        var resource = (Silk.NET.Direct3D12.ID3D12Resource*) native;
        resource->AddRef();
        return resource->Release();
    }
#else
    private static nint AddNativeReference(GraphicsResource resource) => 0;
#endif

    [Fact]
    public void ResourcesCreatedOnAWorkerThreadWhileTheMainThreadSubmitsHaveTheirData()
    {
        var game = new TestResourceUploads();
        game.FrameGameSystem.IsUnitTestFeeding = true;
        game.FrameGameSystem.Draw(0, () =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            const int Count = 64;
            var created = new BlockingCollection<(Texture Texture, Color[] Pixels)>();

            var worker = Task.Run(() =>
            {
                try
                {
                    for (var i = 0; i < Count; i++)
                    {
                        var pixels = Enumerable.Range(0, 64 * 64).Select(texel => new Color((byte) i, (byte) texel, (byte) (texel >> 8), 255)).ToArray();
                        created.Add((Texture.New2D(device, 64, 64, PixelFormat.R8G8B8A8_UNorm, pixels), pixels));
                    }
                }
                finally
                {
                    created.CompleteAdding();
                }
            });

            // Each read submits the Command List, while the worker records and submits more uploads
            foreach (var (texture, pixels) in created.GetConsumingEnumerable())
            {
                using (texture)
                    Assert.Equal(pixels, texture.ReadBack<Color>(commandList).Wait());
            }
            worker.GetAwaiter().GetResult();
        });

        RunGameTest(game);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUploadIsCompleteOnceTheGraphicsQueueNeedsNoWaitForIt(bool useCopyQueue)
    {
        var previous = GraphicsDevice.UseCopyQueue;
        GraphicsDevice.UseCopyQueue = useCopyQueue;
        try
        {
            var game = new TestResourceUploads();
            game.FrameGameSystem.IsUnitTestFeeding = true;
            game.FrameGameSystem.Draw(0, () =>
            {
                var device = game.GraphicsDevice;

                using var empty = Texture.New2D(device, 32, 32, PixelFormat.R8G8B8A8_UNorm);
                Assert.True(empty.IsUploadComplete);

                // 256 KB, above the size of the uploads that go on the graphics queue
                using var texture = Texture.New2D(device, 256, 256, PixelFormat.R8G8B8A8_UNorm, new Color[256 * 256]);
                Assert.False(texture.IsUploadComplete);

                // On the graphics queue, the later submissions run after the upload; on a copy queue, the upload has to complete
                device.Uploader.Submit();
                if (device.CopyQueue != device.GraphicsQueue)
                {
                    Assert.NotNull(texture.PendingUpload);
                    texture.WriteSyncPoint.Wait();
                }
                Assert.True(texture.IsUploadComplete);
            });

            RunGameTest(game);
        }
        finally
        {
            GraphicsDevice.UseCopyQueue = previous;
        }
    }

    // Direct3D 12 always has copy queues; Vulkan uses a family with transfer but neither graphics nor compute
    private static bool HasCopyQueue(GraphicsDevice device)
    {
#if STRIDE_GRAPHICS_API_VULKAN
        device.NativeInstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device.NativePhysicalDevice, out uint count);
        var families = new Vortice.Vulkan.VkQueueFamilyProperties[count];
        device.NativeInstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device.NativePhysicalDevice, families);
        foreach (var family in families)
        {
            if ((family.queueFlags & Vortice.Vulkan.VkQueueFlags.Transfer) != 0
                && (family.queueFlags & (Vortice.Vulkan.VkQueueFlags.Graphics | Vortice.Vulkan.VkQueueFlags.Compute)) == 0)
                return true;
        }
        return false;
#else
        return true;
#endif
    }
}

#endif
