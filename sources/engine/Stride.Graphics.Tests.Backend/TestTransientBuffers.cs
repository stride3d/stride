// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   The Buffers of <see cref="CommandList.AllocateTransient"/> go back to the pool of the device once the frame that used
///   them completes on the graphics queue, and only then.
/// </summary>
public class TestTransientBuffers : BackendTestGameBase
{
    [Theory]
    [InlineData(3 << 20)]
    [InlineData(12 << 20)]
    public void TheTransientBuffersAreReusedOnceTheirFrameCompletes(int allocationSize)
    {
        const int FrameCount = 40;
        const int AllocationsPerFrame = 2;

        var game = new TestTransientBuffers();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        var bufferCount = 0;
        QueueBlocker blocker = null;
        for (var frame = 0; frame < FrameCount; frame++)
        {
            var currentFrame = frame;
            game.FrameGameSystem.Draw(frame, () =>
            {
                // The copy queue completes no frame: only the graphics queue reads the Buffers
                var device = game.GraphicsDevice;
                if (currentFrame == 0 && device.CopyQueue != device.GraphicsQueue)
                {
                    blocker = new QueueBlocker(device, device.CopyQueue);
                    device.CopyQueue.Signal();
                }

                // Each takes a Buffer of its own: without reuse, every frame would take new ones
                for (var i = 0; i < AllocationsPerFrame; i++)
                    game.GraphicsContext.CommandList.AllocateTransient(allocationSize);

                bufferCount = Math.Max(bufferCount, device.TransientBuffers.BufferCount);

                if (currentFrame == FrameCount - 1)
                    blocker?.Dispose();
            });
        }

        RunGameTest(game);

        // The Buffers the GPU may still read when a frame allocates: those of the frames in flight, and of this one
        Assert.InRange(bufferCount, AllocationsPerFrame, AllocationsPerFrame * (GraphicsDevice.MaxFramesInFlight + 1));
    }

    [Fact]
    public void ABufferIsNotReusedBeforeItsFrameCompletes()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var pool = device.TransientBuffers;

            // The current frame has not ended
            var inFlight = pool.Acquire(16);
            pool.Retire([inFlight], device.Frames.CurrentFrame);
            Assert.False(device.Frames.IsCompleted(device.Frames.CurrentFrame));

            var other = pool.Acquire(16);
            Assert.NotSame(inFlight, other);

            pool.Retire([other], device.Frames.CurrentFrame);
        });
    }

    [Fact]
    public void ALargerAllocationGetsABufferOfTheNextSizeThatALaterAllocationReuses()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var pool = device.TransientBuffers;

            var large = pool.Acquire(TransientBufferPool.BufferSize + 1);
            Assert.Equal(2 * TransientBufferPool.BufferSize, large.Size);

            pool.Retire([large], device.Frames.LastCompletedFrame);
            var next = pool.Acquire(2 * TransientBufferPool.BufferSize - 16);
            Assert.Same(large, next);

            pool.Retire([next], device.Frames.CurrentFrame);
        });
    }

    [Fact]
    public void ABufferLargerThanTheLargestSizeIsDestroyedAtTheEndOfAFrameNotByAnAllocation()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var pool = device.TransientBuffers;

            var large = pool.Acquire(TransientBufferPool.MaxClassSize + 1);
            Assert.Equal(TransientBufferPool.MaxClassSize + 1, large.Size);

            pool.Retire([large], device.Frames.LastCompletedFrame);
            var next = pool.Acquire(16);
            Assert.NotSame(large, next);
            Assert.False(large.Buffer.IsDisposed);

            pool.Reclaim();
            Assert.True(large.Buffer.IsDisposed);

            pool.Retire([next], device.Frames.CurrentFrame);
        });
    }

    [Fact]
    public void AClosedCommandListAllocates()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            using var commandList = CommandList.New(device);
            commandList.Close();

            var allocation = commandList.AllocateTransient(64);

            Assert.NotNull(allocation.Buffer);
            Assert.NotEqual(0, allocation.Pointer);
        });
    }
}

#endif
