// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Linq;
using System.Threading;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   An upload below <see cref="ResourceUploader.SmallUploadSize"/> runs on the graphics queue, so that the Command Lists
///   that use its resource don't wait for the larger uploads of the copy queue.
/// </summary>
public class TestUploadRouting : BackendTestGameBase
{
    [SkippableFact]
    public void ASmallUploadAfterALargeOneIsUsableWithoutWaitingForIt()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.If(device.CopyQueue == device.GraphicsQueue, "Without a copy queue, every upload runs on the graphics queue.");

            // The large upload can't complete before the test releases its copy queue
            using (var blocker = new QueueBlocker(device, device.UrgentCopyQueue))
            {
                var large = Enumerable.Range(0, 4 << 20).ToArray();
                using var largeBuffer = Buffer.Structured.New(device, large, unorderedAccess: true);
                var small = Enumerable.Range(0, 1024).ToArray();
                using var smallBuffer = Buffer.Structured.New(device, small, unorderedAccess: true);

                device.Uploader.Submit();
                Assert.Same(device.UrgentCopyQueue.Fence, largeBuffer.WriteSyncPoint.Fence);
                Assert.Same(device.GraphicsQueue.Fence, smallBuffer.WriteSyncPoint.Fence);

                // The graphics queue runs the small upload before its next submission, whatever the copy queue does
                Assert.True(smallBuffer.IsUploadComplete);

                // A submission that uses only the small buffer completes while the large upload can't
                using var readback = Buffer.New(device, small.Length * sizeof(int), BufferFlags.None, CpuAccess.Read);
                commandList.Copy(smallBuffer, readback);
                var submission = commandList.Flush();
                commandList.Reset();
                Assert.True(SpinWait.SpinUntil(() => submission.IsCompleted, TimeSpan.FromSeconds(10)), "The submission waited for the large upload.");
                Assert.False(largeBuffer.WriteSyncPoint.IsCompleted);
                Assert.NotNull(largeBuffer.PendingUpload);
                Assert.Equal(small, readback.ReadBack<int>(commandList).Wait());

                blocker.Release();
                Assert.Equal(large, largeBuffer.ReadBack<int>(commandList).Wait());
            }
        });
    }

    [Fact]
    public void AnUploadOfTheThresholdSizeRunsOnTheCopyLane()
    {
        PerformTest(game =>
        {
            var uploader = game.GraphicsDevice.Uploader;

            Assert.Same(uploader.GraphicsLane, uploader.LaneFor(ResourceUploader.SmallUploadSize - 1));
            Assert.Same(uploader.CopyLane, uploader.LaneFor(ResourceUploader.SmallUploadSize));
            Assert.Equal(game.GraphicsDevice.UrgentCopyQueue, uploader.CopyLane.Queue);
        });
    }
}

#endif
