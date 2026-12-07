// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;

using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics;

/// <summary>
///   A Direct3D 12 Command Queue and the fence its submissions signal.
/// </summary>
/// <remarks>
///   The submissions signal the values of <see cref="Fence"/> in order, so a completed value means that the queue has
///   run everything submitted before its signal.
/// </remarks>
internal sealed unsafe class CommandQueue : IDisposable
{
    private ID3D12CommandQueue* nativeQueue;

    /// <summary>
    ///   Serializes the submissions, so that they signal <see cref="Fence"/> in the order the queue runs them.
    /// </summary>
    public readonly object Lock = new();

    /// <summary>
    ///   Gets the fence the submissions signal.
    /// </summary>
    public GraphicsDevice.FenceHelper Fence { get; }

    /// <summary>
    ///   Gets the type of the Command Lists the queue runs.
    /// </summary>
    public CommandListType Type { get; }

    /// <summary>
    ///   Creates a Command Queue of the given type, and its fence.
    /// </summary>
    public CommandQueue(GraphicsDevice device, CommandListType type)
    {
        Type = type;
        var description = new CommandQueueDesc { Type = type };
        HResult result = device.NativeDevice.CreateCommandQueue(in description, out ComPtr<ID3D12CommandQueue> queue);

        if (result.IsFailure)
            result.Throw();

        nativeQueue = queue;
        Fence = new GraphicsDevice.FenceHelper(device);
    }

    /// <summary>
    ///   Gets the internal Direct3D 12 Command Queue.
    /// </summary>
    /// <remarks>
    ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
    ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
    /// </remarks>
    public ComPtr<ID3D12CommandQueue> NativeQueue => ToComPtr(nativeQueue);

    /// <summary>
    ///   Submits Command Lists without a signal: a later <see cref="Signal"/> covers them. Call under <see cref="Lock"/>.
    /// </summary>
    public void Submit(ID3D12CommandList** commandLists, uint count)
    {
        if (count > 0)
            nativeQueue->ExecuteCommandLists(count, commandLists);
    }

    /// <summary>
    ///   Submits a Command List, then signals the fence.
    /// </summary>
    /// <returns>The sync point of the Command List.</returns>
    public GpuSyncPoint Execute(ID3D12CommandList* commandList)
    {
        lock (Lock)
        {
            Submit(&commandList, 1);
            return Fence.Signal(nativeQueue);
        }
    }

    /// <summary>
    ///   Makes the queue wait on the GPU for a sync point of another queue, before the work submitted after this call.
    ///   Call under <see cref="Lock"/>.
    /// </summary>
    public void Wait(GpuSyncPoint syncPoint)
    {
        if (syncPoint.Fence is not { } fence || fence == Fence)
            return;

        HResult result = nativeQueue->Wait(fence.NativeFence, syncPoint.Value);
        if (result.IsFailure)
            result.Throw();
    }

    /// <summary>
    ///   Signals the fence after everything submitted so far.
    /// </summary>
    /// <returns>The sync point of the signal.</returns>
    public GpuSyncPoint Signal()
    {
        lock (Lock)
            return Fence.Signal(nativeQueue);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        SafeRelease(ref nativeQueue);
        Fence.Dispose();
    }
}

#endif
