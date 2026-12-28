// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Threading;

namespace Stride.Graphics;

/// <summary>
///   A point of GPU work, such as the end of a submission of Command Lists: the CPU can check whether the GPU completed
///   the work up to it, or wait for it.
/// </summary>
/// <remarks>
///   <para>
///     <see cref="GraphicsDevice.ExecuteCommandList(CompiledCommandList)"/>,
///     <see cref="GraphicsDevice.ExecuteCommandLists(int, CompiledCommandList[])"/> and <see cref="CommandList.Flush"/>
///     return the sync point of their submission. Once it is completed, the GPU no longer reads or writes the memory
///     that submission used, so the CPU can read what the GPU wrote, or write memory the GPU read.
///   </para>
///   <para>
///     Only a submission creates one, so a wait on it always ends. The <see langword="default"/> value stands for no
///     pending work, and is always completed.
///   </para>
///   <para>
///     <see cref="IsCompleted"/> and <see cref="Wait()"/> work on any thread, while other threads record and submit:
///     they read a fence, and never touch a Command List or the device context.
///   </para>
///   <para>
///     On Direct3D 11 the immediate context signals a fence at <see cref="CommandList.Flush"/> and at the end of each
///     frame, which then returns the sync point. Without <c>ID3D11Fence</c> (before Direct3D 11.4), and on the Null
///     device, a sync point is always completed.
///   </para>
/// </remarks>
public readonly struct GpuSyncPoint
{
#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
    private readonly GraphicsDevice.FenceHelper fence;

    /// <summary>
    ///   Gets the signaled fence value, for the queues of resources that are released once their fence reaches a value.
    /// </summary>
    internal ulong Value { get; }

    /// <summary>
    ///   Gets the fence that was signaled, or <see langword="null"/> for the <see langword="default"/> value. A queue
    ///   waits for the sync point on the GPU through it (see <c>CommandQueue</c>).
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
#else
    /// <summary>
    ///   Gets a value indicating whether the GPU has completed the work up to this point.
    /// </summary>
    public bool IsCompleted => true;
#endif

    /// <summary>
    ///   Blocks until the GPU has completed the work up to this point. To go on without waiting, check
    ///   <see cref="IsCompleted"/> in a later frame.
    /// </summary>
    public void Wait() => Wait(Timeout.Infinite);

    /// <summary>
    ///   Blocks until the GPU has completed the work up to this point, or the timeout elapses. To go on without waiting,
    ///   check <see cref="IsCompleted"/> in a later frame.
    /// </summary>
    /// <param name="millisecondsTimeout">
    ///   The maximum time to wait, in milliseconds, or <see cref="Timeout.Infinite"/> to wait indefinitely.
    ///   With <c>0</c>, the method only checks whether the work is completed.
    /// </param>
    /// <returns><see langword="true"/> if the work is completed; <see langword="false"/> if the wait timed out.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///   <paramref name="millisecondsTimeout"/> is negative and is not <see cref="Timeout.Infinite"/>.
    /// </exception>
    public bool Wait(int millisecondsTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, Timeout.Infinite);
        if (IsCompleted)
            return true;

#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
        using var stall = GpuStalls.Begin(fence.Device, "GpuSyncPoint.Wait", "Check IsCompleted in a later frame instead.");
#endif
        return WaitUntracked(millisecondsTimeout);
    }

    /// <summary>
    ///   Blocks until the GPU has completed the work up to this point, or the timeout elapses, without counting the wait as
    ///   a stall: for the frame pacing, <c>WaitForGpuIdle</c>, and the waits of Dispose and Resize.
    /// </summary>
    internal bool WaitUntracked(int millisecondsTimeout = Timeout.Infinite)
    {
#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
        return fence is null || fence.WaitForFenceCPUInternal(Value, millisecondsTimeout);
#else
        return true;
#endif
    }
}
