// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Threading;

namespace Stride.Graphics;

/// <summary>
///   Numbers the frames of a Graphics Device, and tells when the GPU has completed each: a frame ends at a sync point
///   of the graphics queue and one of each copy queue.
/// </summary>
/// <remarks>
///   A resource that a frame may still use, on either queue, is released once the frame is completed. The frame
///   throttle waits for the graphics queue, and for a copy queue only when it is many frames behind, so that a long
///   upload doesn't hold the rendering back.
/// </remarks>
internal sealed class FrameTimeline
{
    private readonly object lockObject = new();

    // The frames that ended and that the GPU may not have completed, oldest first: their sync points complete in this order
    private readonly Queue<PendingFrame> pendingFrames = new();

    private ulong currentFrame = 1;
    private ulong lastCompletedFrame;

    /// <summary>
    ///   Gets the number of the frame being recorded. The first frame is 1.
    /// </summary>
    public ulong CurrentFrame => Volatile.Read(ref currentFrame);

    /// <summary>
    ///   Gets the last frame the GPU is known to have completed, on every queue, or 0.
    /// </summary>
    public ulong LastCompletedFrame => Volatile.Read(ref lastCompletedFrame);

    /// <summary>
    ///   Ends the current frame at a sync point of each queue, and starts the next one.
    /// </summary>
    /// <param name="graphicsEnd">A sync point of the graphics queue that follows all the work submitted to it in the frame.</param>
    /// <param name="copyEnd">
    ///   A sync point of the copy queue that follows all the work submitted to it in the frame, or <see langword="default"/>
    ///   when the uploads run on the graphics queue.
    /// </param>
    /// <param name="urgentCopyEnd">
    ///   A sync point of the second copy queue that follows all the work submitted to it in the frame, or
    ///   <see langword="default"/> when the device has none.
    /// </param>
    /// <returns>The frame that ended.</returns>
    /// <remarks>
    ///   Call under the lock of the graphics queue, so that the frames end at sync points in the same order.
    /// </remarks>
    public ulong EndFrame(GpuSyncPoint graphicsEnd, GpuSyncPoint copyEnd, GpuSyncPoint urgentCopyEnd)
    {
        lock (lockObject)
        {
            var frame = currentFrame;
            pendingFrames.Enqueue(new PendingFrame(frame, graphicsEnd, copyEnd, urgentCopyEnd));
            Volatile.Write(ref currentFrame, frame + 1);
            return frame;
        }
    }

    /// <summary>
    ///   Determines whether the GPU has completed a frame, on every queue.
    /// </summary>
    public bool IsCompleted(ulong frame)
    {
        if (frame <= LastCompletedFrame)
            return true;

        lock (lockObject)
        {
            while (pendingFrames.TryPeek(out var pending) && pending.GraphicsEnd.IsCompleted && pending.CopyEnd.IsCompleted && pending.UrgentCopyEnd.IsCompleted)
            {
                pendingFrames.Dequeue();
                Volatile.Write(ref lastCompletedFrame, pending.Frame);
            }
            return frame <= lastCompletedFrame;
        }
    }

    /// <summary>
    ///   Determines whether the graphics queue has completed a frame. The copy queues may still run uploads recorded in it.
    /// </summary>
    public bool IsCompletedOnGraphicsQueue(ulong frame)
        => frame < CurrentFrame && (FindPendingFrame(frame) is not { } pending || pending.GraphicsEnd.IsCompleted);

    /// <summary>
    ///   Blocks the calling thread until the graphics queue has completed a frame that ended. The copy queues may still
    ///   run uploads recorded in it.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="frame"/> has not ended, so the wait would never end.</exception>
    public void WaitForGraphicsQueue(ulong frame)
    {
        if (FindPendingFrame(frame) is not { } pending)
            return;

        pending.GraphicsEnd.WaitUntracked();
        IsCompleted(frame);
    }

    /// <summary>
    ///   Blocks the calling thread until the GPU has completed a frame that ended, on every queue.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="frame"/> has not ended, so the wait would never end.</exception>
    public void Wait(ulong frame)
    {
        if (FindPendingFrame(frame) is not { } pending)
            return;

        pending.GraphicsEnd.WaitUntracked();
        pending.CopyEnd.WaitUntracked();
        pending.UrgentCopyEnd.WaitUntracked();
        IsCompleted(frame);
    }

    /// <summary>
    ///   Gets the sync points of a frame that ended, or <see langword="null"/> when the GPU has completed it.
    /// </summary>
    private PendingFrame? FindPendingFrame(ulong frame)
    {
        lock (lockObject)
        {
            if (frame >= currentFrame)
                throw new InvalidOperationException($"Waiting on frame {frame}, but the last frame that ended is {currentFrame - 1}.");

            foreach (var pending in pendingFrames)
            {
                if (pending.Frame == frame)
                    return pending;
            }
            return null;
        }
    }

    private readonly record struct PendingFrame(ulong Frame, GpuSyncPoint GraphicsEnd, GpuSyncPoint CopyEnd, GpuSyncPoint UrgentCopyEnd);
}

#endif
