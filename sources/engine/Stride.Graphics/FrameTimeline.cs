// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Threading;

namespace Stride.Graphics;

/// <summary>
///   Numbers the frames of a Graphics Device, and tells when the GPU has completed each: a frame ends at a sync point
///   of the graphics queue.
/// </summary>
/// <remarks>
///   A resource that a frame may still use is released once the frame is completed.
/// </remarks>
internal sealed class FrameTimeline
{
    private readonly object lockObject = new();

    // The frames that ended and that the GPU may not have completed, oldest first: their sync points complete in this order
    private readonly Queue<(ulong Frame, GpuSyncPoint End)> pendingFrames = new();

    private ulong currentFrame = 1;
    private ulong lastCompletedFrame;

    /// <summary>
    ///   Gets the number of the frame being recorded. The first frame is 1.
    /// </summary>
    public ulong CurrentFrame => Volatile.Read(ref currentFrame);

    /// <summary>
    ///   Gets the last frame the GPU is known to have completed, or 0.
    /// </summary>
    public ulong LastCompletedFrame => Volatile.Read(ref lastCompletedFrame);

    /// <summary>
    ///   Ends the current frame at a sync point, and starts the next one.
    /// </summary>
    /// <param name="end">A sync point of the graphics queue that follows all the work submitted in the frame.</param>
    /// <returns>The frame that ended.</returns>
    /// <remarks>
    ///   Call under the lock of the queue, so that the frames end at sync points in the same order.
    /// </remarks>
    public ulong EndFrame(GpuSyncPoint end)
    {
        lock (lockObject)
        {
            var frame = currentFrame;
            pendingFrames.Enqueue((frame, end));
            Volatile.Write(ref currentFrame, frame + 1);
            return frame;
        }
    }

    /// <summary>
    ///   Determines whether the GPU has completed a frame.
    /// </summary>
    public bool IsCompleted(ulong frame)
    {
        if (frame <= LastCompletedFrame)
            return true;

        lock (lockObject)
        {
            while (pendingFrames.TryPeek(out var pending) && pending.End.IsCompleted)
            {
                pendingFrames.Dequeue();
                Volatile.Write(ref lastCompletedFrame, pending.Frame);
            }
            return frame <= lastCompletedFrame;
        }
    }

    /// <summary>
    ///   Blocks the calling thread until the GPU has completed a frame that ended.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="frame"/> has not ended, so the wait would never end.</exception>
    public void Wait(ulong frame)
    {
        GpuSyncPoint end = default;
        lock (lockObject)
        {
            if (frame <= lastCompletedFrame)
                return;
            if (frame >= currentFrame)
                throw new InvalidOperationException($"Waiting on frame {frame}, but the last frame that ended is {currentFrame - 1}.");

            foreach (var pending in pendingFrames)
            {
                if (pending.Frame == frame)
                {
                    end = pending.End;
                    break;
                }
            }
        }

        end.Wait();
        IsCompleted(frame);
    }
}

#endif
