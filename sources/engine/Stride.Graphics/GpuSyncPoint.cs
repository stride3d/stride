// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System.Threading;

namespace Stride.Graphics;

/// <summary>
///   A point of GPU work: a value that a fence of the Graphics Device has been signaled with.
/// </summary>
/// <remarks>
///   Only a signal creates one, so a wait on it always ends. The <see langword="default"/> value stands for no pending
///   work, and is always completed.
/// </remarks>
internal readonly struct GpuSyncPoint
{
    private readonly GraphicsDevice.FenceHelper fence;

    /// <summary>
    ///   Gets the signaled fence value, for the queues of resources that are released once their fence reaches a value.
    /// </summary>
    internal ulong Value { get; }

    /// <summary>
    ///   Gets the fence that was signaled, or <see langword="null"/> for the <see langword="default"/> value. A queue
    ///   waits for the sync point on the GPU through it (see <see cref="CommandQueue"/>).
    /// </summary>
    internal GraphicsDevice.FenceHelper Fence => fence;

    /// <summary>
    ///   Initializes a new <see cref="GpuSyncPoint"/>. Only <see cref="GraphicsDevice.FenceHelper"/> creates one, when it signals.
    /// </summary>
    internal GpuSyncPoint(GraphicsDevice.FenceHelper fence, ulong value)
    {
        this.fence = fence;
        Value = value;
    }

    /// <summary>
    ///   Gets a value indicating whether the GPU has completed the work up to this point.
    /// </summary>
    public bool IsCompleted => fence is null || fence.IsFenceCompleteInternal(Value);

    /// <summary>
    ///   Blocks the calling thread until the GPU has completed the work up to this point.
    /// </summary>
    public void Wait() => Wait(Timeout.Infinite);

    /// <summary>
    ///   Blocks the calling thread until the GPU has completed the work up to this point, or the timeout elapses.
    /// </summary>
    /// <param name="millisecondsTimeout">The maximum time to wait, or <see cref="Timeout.Infinite"/> to wait indefinitely.</param>
    /// <returns><see langword="true"/> if the work is completed; <see langword="false"/> if the wait timed out.</returns>
    public bool Wait(int millisecondsTimeout) => fence is null || fence.WaitForFenceCPUInternal(Value, millisecondsTimeout);
}

#endif
