// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System.Collections.Generic;
using System.Diagnostics;

using Stride.Core.Threading;

namespace Stride.Graphics;

/// <summary>
///   A buffer in upload memory, mapped for its whole life: the CPU writes data in it, and the GPU copies the data from it.
/// </summary>
internal sealed partial class UploadBuffer : IPooledBuffer
{
    /// <summary>
    ///   Gets the address where the buffer is mapped.
    /// </summary>
    public nint MappedAddress { get; init; }

    /// <summary>
    ///   Gets the size of the buffer, in bytes.
    /// </summary>
    public int Size { get; init; }

    // The bytes already allocated, from the start of the buffer
    private int offset;

    /// <summary>
    ///   Allocates memory at the end of what the buffer already gives, if it has room.
    /// </summary>
    /// <param name="size">The size of the memory, in bytes.</param>
    /// <param name="alignment">The alignment of the offset, or <c>0</c> for none.</param>
    /// <param name="allocationOffset">When the method returns <see langword="true"/>, the offset of the memory in the buffer.</param>
    /// <returns><see langword="true"/> if the buffer had room; otherwise, <see langword="false"/>.</returns>
    public bool TryAllocate(int size, int alignment, out int allocationOffset)
    {
        allocationOffset = alignment > 0 ? (offset + alignment - 1) / alignment * alignment : offset;
        if (allocationOffset + (long) size > Size)
            return false;

        offset = allocationOffset + size;
        return true;
    }

    /// <summary>
    ///   Makes the whole buffer available again.
    /// </summary>
    public void Reset() => offset = 0;
}

/// <summary>
///   The upload buffers of a Graphics Device: the ones the GPU no longer reads, and the ones it reads until a sync point.
/// </summary>
/// <remarks>
///   Each user fills buffers of its own: each upload of <see cref="ResourceUploader"/>, and each <see cref="CommandList"/>.
///   A buffer is retired at the sync point of the submission that read it, and is free again once that sync point is
///   completed. The queues complete their sync points in any order between them, so any retired buffer can be the next
///   one to be free.
/// </remarks>
internal sealed partial class UploadBufferPool(GraphicsDevice device) : SizeClassBufferPool<UploadBuffer, GpuSyncPoint>(BufferSize)
{
    /// <summary>
    ///   The size of the smallest upload buffer, in bytes.
    /// </summary>
    public const int BufferSize = 4 << 20;

    private readonly GraphicsDevice device = device;

    /// <summary>
    ///   Allocates memory in the upload buffer a user fills, or in a new one when it has no room.
    /// </summary>
    /// <param name="current">The buffer the user fills, replaced by a new one when it has no room.</param>
    /// <param name="filled">The buffers the user filled since its last submission, which a new buffer is added to.</param>
    /// <param name="size">The size of the memory, in bytes.</param>
    /// <param name="alignment">The alignment of the offset, or <c>0</c> for none.</param>
    /// <param name="offset">When the method returns, the offset of the memory in <paramref name="current"/>.</param>
    /// <returns>The address of the memory, to write the data at.</returns>
    public nint Allocate(ref UploadBuffer current, List<UploadBuffer> filled, int size, int alignment, out int offset)
    {
        Debug.Assert(size > 0, "Size must be greater than zero.");

        if (current is null || !current.TryAllocate(size, alignment, out offset))
        {
            current = Acquire(size);
            filled.Add(current);

            var allocated = current.TryAllocate(size, alignment, out offset);
            Debug.Assert(allocated, "A new upload buffer is large enough for the allocation.");
        }
        return current.MappedAddress + offset;
    }

    /// <inheritdoc/>
    /// <remarks>
    ///   A sync point of <see langword="default"/> is completed: buffers that were never submitted.
    /// </remarks>
    protected override bool IsCompleted(GpuSyncPoint syncPoint) => syncPoint.IsCompleted;
}

/// <summary>
///   The upload buffer with room left that the submissions of a queue go on filling, so that many small ones share it.
/// </summary>
/// <remarks>
///   The queue completes its submissions in order: the buffer waits only for the last one that read it.
/// </remarks>
internal sealed class OpenUploadBuffer(GraphicsDevice device)
{
    private UploadBuffer buffer;
    private GpuSyncPoint syncPoint;

    /// <summary>
    ///   Takes the buffer to allocate memory at its end, if it has room: the caller then has it for itself.
    /// </summary>
    public bool TryAllocate(int size, int alignment, out UploadBuffer allocated, out int offset)
    {
        allocated = null;
        offset = 0;
        if (buffer is null)
            return false;

        if (buffer.TryAllocate(size, alignment, out offset))
        {
            allocated = buffer;
            buffer = null;
            return true;
        }

        // Full, unless the upload needs a buffer of a larger size anyway
        if (size <= UploadBufferPool.BufferSize)
        {
            device.UploadBuffers.Retire([buffer], syncPoint);
            buffer = null;
        }
        return false;
    }

    /// <summary>
    ///   Retires the buffers a submission reads, except one that the next submissions fill when there is none yet.
    /// </summary>
    /// <param name="buffers">The buffers. The method clears the list.</param>
    /// <param name="submission">The sync point of the submission.</param>
    public void KeepOneAndRetire(List<UploadBuffer> buffers, GpuSyncPoint submission)
    {
        var index = buffer is null ? buffers.FindLastIndex(candidate => candidate.Size == UploadBufferPool.BufferSize) : -1;
        if (index >= 0)
        {
            buffer = buffers[index];
            syncPoint = submission;
            buffers.RemoveAt(index);
        }
        device.UploadBuffers.Retire(buffers, submission);
    }
}

public partial class CommandList
{
    // The upload buffer the Command List fills, one of the upload buffers of its open recording
    private UploadBuffer uploadBuffer;

    /// <summary>
    ///   Allocates memory in an upload buffer of the open recording. The GPU reads the buffer until the submission of the
    ///   recording completes.
    /// </summary>
    /// <param name="size">The size of the memory, in bytes.</param>
    /// <param name="alignment">The alignment of the offset, or <c>0</c> for none.</param>
    /// <param name="buffer">When the method returns, the upload buffer of the memory.</param>
    /// <param name="offset">When the method returns, the offset of the memory in <paramref name="buffer"/>.</param>
    /// <returns>The address of the memory, to write the data at.</returns>
    internal nint AllocateUploadMemory(int size, int alignment, out UploadBuffer buffer, out int offset)
    {
        var address = GraphicsDevice.UploadBuffers.Allocate(ref uploadBuffer, OpenCommandList.UploadBuffers, size, alignment, out offset);
        buffer = uploadBuffer;
        return address;
    }

    /// <summary>
    ///   Retires the upload buffers of the open recording, which is never submitted, when the Command List is destroyed.
    /// </summary>
    private void RetireUnsubmittedUploadBuffers()
    {
        uploadBuffer = null;
        if (currentCommandList.UploadBuffers is not { } uploadBuffers)
            return;

        GraphicsDevice.UploadBuffers.Retire(uploadBuffers, default(GpuSyncPoint));
        GraphicsDevice.UploadBufferLists.Release(uploadBuffers);
        currentCommandList.UploadBuffers = null;
    }
}

public partial class GraphicsDevice
{
    /// <summary>
    ///   The upload buffers of the device, which <see cref="ResourceUploader"/> and the Command Lists fill.
    /// </summary>
    internal UploadBufferPool UploadBuffers;

    /// <summary>
    ///   Concurrent pool for lists of the upload buffers a Command List fills.
    /// </summary>
    internal readonly ConcurrentPool<List<UploadBuffer>> UploadBufferLists = new(() => []);
}

#endif
