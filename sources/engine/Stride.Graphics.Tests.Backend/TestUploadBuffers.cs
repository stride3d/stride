// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Linq;

using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   The upload buffers go back to the pool of the device once the submission that read them completes, and only then.
/// </summary>
public class TestUploadBuffers : BackendTestGameBase
{
    private const int UploadSize = 1 << 20;

    [Fact]
    public void TheUploadBuffersOfACommandListAreReusedOnceItsSubmissionCompletes()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var pool = device.UploadBuffers;
            using var commandList = CommandList.New(device);
            var values = new int[UploadSize / sizeof(int)];
            using var buffer = Buffer.Structured.New(device, values, unorderedAccess: true);

            device.Uploader.Submit();
            int? bufferCount = null;
            for (var i = 0; i < 16; i++)
            {
                values.AsSpan().Fill(i);
                buffer.SetData(commandList, values);
                commandList.Flush().Wait();
                commandList.Reset();

                // Without reuse, every 4 MB of uploads would take a new buffer
                bufferCount ??= pool.BufferCount;
                Assert.True(pool.BufferCount <= bufferCount, $"Upload {i} took a new upload buffer.");
            }

            Assert.All(buffer.ReadBack<int>(commandList).Wait(), value => Assert.Equal(15, value));
        });
    }

    [Fact]
    public void TheUploadBuffersOfADestroyedCommandListAreReused()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var pool = device.UploadBuffers;
            var values = new int[UploadSize / sizeof(int)];
            using var buffer = Buffer.Structured.New(device, values, unorderedAccess: true);
            device.Uploader.Submit();

            int? bufferCount = null;
            for (var i = 0; i < 8; i++)
            {
                // Destroyed while recording: never submitted, so the GPU never reads its upload buffer
                var commandList = CommandList.New(device);
                buffer.SetData(commandList, values);
                commandList.Dispose();

                bufferCount ??= pool.BufferCount;
                Assert.True(pool.BufferCount <= bufferCount, $"Upload {i} took a new upload buffer.");
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheUploadBuffersOfTheBatchesAreReusedOnceTheirSubmissionCompletes(bool useCopyQueue)
    {
        var previous = GraphicsDevice.UseCopyQueue;
        GraphicsDevice.UseCopyQueue = useCopyQueue;
        try
        {
            PerformTest(game =>
            {
                var device = game.GraphicsDevice;
                var pool = device.UploadBuffers;
                var values = new int[UploadSize / sizeof(int)];

                device.Uploader.Submit();
                int? bufferCount = null;
                for (var i = 0; i < 16; i++)
                {
                    values.AsSpan().Fill(i);
                    using var buffer = Buffer.Structured.New(device, values, unorderedAccess: true);
                    device.Uploader.Submit();
                    buffer.WriteSyncPoint.Wait();

                    bufferCount ??= pool.BufferCount;
                    Assert.True(pool.BufferCount <= bufferCount, $"Upload {i} took a new upload buffer.");
                }
            });
        }
        finally
        {
            GraphicsDevice.UseCopyQueue = previous;
        }
    }

    [Fact]
    public void SmallUploadsSubmittedOneByOneShareAnUploadBuffer()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var data = new byte[1024];
            device.Uploader.Submit();
            var bufferCount = device.UploadBuffers.BufferCount;

            // The queue completes no submission: each upload would keep a buffer of its own
            using var blocker = new QueueBlocker(device, device.Uploader.LaneFor(data.Length).Queue);
            for (var i = 0; i < 16; i++)
            {
                // Destroying a resource submits its pending upload
                Buffer.New(device, data, BufferFlags.VertexBuffer, CpuAccess.None).Dispose();
            }

            Assert.InRange(device.UploadBuffers.BufferCount, 1, bufferCount + 1);
        });
    }

    [Fact]
    public void AnUploadBufferBeingFilledIsNotReusedWhenItsEarlierUploadsComplete()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var values = new int[UploadSize / sizeof(int)];
            var lane = device.Uploader.LaneFor(UploadSize);

            // The next upload shares the buffer of this one
            device.Uploader.Submit();
            using var earlier = Buffer.Structured.New(device, values);
            lane.AllocateUploadMemory(256, alignment: 0, out var filling, out var offset);
            Assert.True(offset >= UploadSize);

            // The earlier upload completes while the buffer is being filled
            device.Uploader.Submit();
            earlier.WriteSyncPoint.Wait();
            for (var i = 0; i < 4; i++)
            {
                lane.AllocateUploadMemory(UploadBufferPool.BufferSize, alignment: 0, out var other, out _);
                Assert.NotSame(filling, other);
            }
        });
    }

    [Fact]
    public void AnUploadBufferIsNotReusedBeforeItsSyncPointCompletes()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var pool = device.UploadBuffers;
            var filled = new List<UploadBuffer>();

            UploadBuffer pending = null;
            pool.Allocate(ref pending, filled, 256, alignment: 0, out _);
            var never = new GpuSyncPoint(device.GraphicsQueue.Fence, device.GraphicsQueue.Fence.LastSignaledValue + 1_000_000);
            pool.Retire(filled, never);

            var acquired = new List<UploadBuffer>();
            for (var i = 0; i < 4; i++)
            {
                UploadBuffer current = null;
                pool.Allocate(ref current, filled, 256, alignment: 0, out _);
                acquired.Add(current);
                pool.Retire(filled, default(GpuSyncPoint));
            }

            Assert.DoesNotContain(pending, acquired);
            // The completed ones are reused
            Assert.True(acquired.Distinct().Count() < acquired.Count);
        });
    }

    [Fact]
    public void AnUploadLargerThanABufferGetsABufferOfTheNextSizeThatALaterUploadReuses()
    {
        PerformTest(game =>
        {
            var pool = game.GraphicsDevice.UploadBuffers;
            var filled = new List<UploadBuffer>();

            UploadBuffer current = null;
            pool.Allocate(ref current, filled, UploadBufferPool.BufferSize + 1, alignment: 0, out var offset);
            Assert.Equal(0, offset);
            Assert.Equal(2 * UploadBufferPool.BufferSize, current.Size);
            var first = current;
            pool.Retire(filled, default(GpuSyncPoint));

            current = null;
            pool.Allocate(ref current, filled, 2 * UploadBufferPool.BufferSize - 16, alignment: 0, out _);
            Assert.Same(first, current);
            pool.Retire(filled, default(GpuSyncPoint));
        });
    }

    [Fact]
    public void AnUploadLargerThanTheLargestSizeGetsABufferOfItsOwnThatIsDestroyedOnceCompleted()
    {
        PerformTest(game =>
        {
            var pool = game.GraphicsDevice.UploadBuffers;
            var filled = new List<UploadBuffer>();
            pool.Reclaim();
            var bufferCount = pool.BufferCount;

            UploadBuffer current = null;
            pool.Allocate(ref current, filled, UploadBufferPool.MaxClassSize + 1, alignment: 0, out var offset);
            Assert.Equal(0, offset);
            Assert.Equal(UploadBufferPool.MaxClassSize + 1, current.Size);
            Assert.Equal(bufferCount + 1, pool.BufferCount);

            pool.Retire(filled, default(GpuSyncPoint));
            pool.Reclaim();
            Assert.Equal(bufferCount, pool.BufferCount);
        });
    }

    [Fact]
    public void ARunOfLargerUploadsReusesItsBuffersAndKeepsThePoolBounded()
    {
        PerformTest(game =>
        {
            var pool = game.GraphicsDevice.UploadBuffers;
            var filled = new List<UploadBuffer>();
            for (var frame = 0; frame < 40; frame++)
                pool.Reclaim();
            var before = pool.BufferCount;

            // 6 MB uploads, each in a buffer of the 8 MB size, completed on the GPU
            const int UploadCount = 40;
            const int UploadSize = 6 << 20;
            void Load()
            {
                for (var i = 0; i < UploadCount; i++)
                {
                    UploadBuffer current = null;
                    pool.Allocate(ref current, filled, UploadSize, alignment: 0, out _);
                }
                pool.Retire(filled, default(GpuSyncPoint));
            }

            Load();
            var afterLoad = pool.BufferCount;
            Assert.Equal(before + UploadCount, afterLoad);

            // A second load takes the same buffers
            Load();
            Assert.Equal(afterLoad, pool.BufferCount);

            // The frame ends destroy the buffers beyond the bytes the pool keeps
            for (var frame = 0; frame < UploadCount; frame++)
                pool.Reclaim();
            Assert.InRange(pool.BufferCount, before, before + (int) (UploadBufferPool.MaxFreeBytes / (2 * UploadBufferPool.BufferSize)));
        });
    }

    [Fact]
    public void ATextureOfTheBufferSizeUploadsFromAPooledBuffer()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var pool = device.UploadBuffers;

            // Completed free buffers, which the next allocations take
            var filled = new List<UploadBuffer>();
            for (var i = 0; i < 2; i++)
            {
                UploadBuffer current = null;
                pool.Allocate(ref current, filled, UploadBufferPool.BufferSize, alignment: 0, out _);
            }
            pool.Retire(filled, default(GpuSyncPoint));
            var bufferCount = pool.BufferCount;

            // 1024 x 1024 RGBA8 is exactly one upload buffer: a buffer of its own would add one to the pool
            const int Size = 1024;
            var pixels = Enumerable.Range(0, Size * Size).Select(i => new Color((byte) i, (byte) (i >> 8), (byte) (i >> 16), 255)).ToArray();
            using var texture = Texture.New2D(device, Size, Size, PixelFormat.R8G8B8A8_UNorm, pixels);
            Assert.Equal(bufferCount, pool.BufferCount);

            Assert.Equal(pixels, texture.ReadBack<Color>(game.GraphicsContext.CommandList).Wait());
        });
    }

    [Fact]
    public void AnUploadAfterALargeLoadDestroysNoBufferAndTheFrameEndsDestroyAFewAtATime()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var pool = device.UploadBuffers;
            var filled = new List<UploadBuffer>();

            // A load that fills many more buffers than the pool keeps, completed on the GPU
            const int LoadBufferCount = 40;
            UploadBuffer current = null;
            for (var i = 0; i < LoadBufferCount; i++)
                pool.Allocate(ref current, filled, UploadBufferPool.BufferSize, alignment: 0, out _);
            pool.Retire(filled, default(GpuSyncPoint));
            var afterLoad = pool.BufferCount;
            Assert.True(afterLoad >= LoadBufferCount);

            // The next upload takes a free buffer and destroys none
            UploadBuffer next = null;
            pool.Allocate(ref next, filled, 256, alignment: 0, out _);
            Assert.Equal(afterLoad, pool.BufferCount);
            pool.Retire(filled, default(GpuSyncPoint));

            // Each frame end destroys at most a few, until the pool keeps only its free buffers
            var count = pool.BufferCount;
            for (var frame = 0; frame < LoadBufferCount; frame++)
            {
                pool.Reclaim();
                Assert.InRange(count - pool.BufferCount, 0, UploadBufferPool.MaxDestroyedPerReclaim);
                count = pool.BufferCount;
            }
            Assert.True(count < afterLoad, "The frame ends destroyed no buffer.");
            var keptBuffers = (int) (UploadBufferPool.MaxFreeBytes / UploadBufferPool.BufferSize);
            Assert.True(count >= keptBuffers, $"The pool kept {count} buffers, fewer than its {keptBuffers} free ones.");
        });
    }
}

#endif
