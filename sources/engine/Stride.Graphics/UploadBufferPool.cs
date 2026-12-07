// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Diagnostics;

using Stride.Core.Threading;

namespace Stride.Graphics;

/// <summary>
///   A buffer in upload memory, mapped for its whole life: the CPU writes data in it, and the GPU copies the data from it.
/// </summary>
internal sealed partial class UploadBuffer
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
///   <para>
///     Each user fills buffers of its own: the batch of <see cref="ResourceUploader"/>, and each <see cref="CommandList"/>.
///     A buffer is retired at the sync point of the submission that read it, and is free again once that sync point is
///     completed. The queues complete their sync points in any order between them, so any retired buffer can be the next
///     one to be free.
///   </para>
///   <para>
///     A buffer is <see cref="BufferSize"/> bytes, or that size times a power of 2 up to <see cref="MaxClassSize"/> for a
///     larger allocation, so that a later upload of a similar size reuses it. An allocation larger than that gets a buffer
///     of its own size, which is destroyed instead of kept: it would hold more memory than the pool keeps. The free buffers
///     beyond <see cref="MaxFreeBytes"/> are destroyed too.
///   </para>
///   <para>
///     Destroying a buffer takes a while (0.3 to 0.5 ms on Direct3D 12), and a load can leave many: an allocation never
///     destroys, so that an upload a frame needs doesn't pay for the load before it. The end of each frame destroys at most
///     <see cref="MaxDestroyedPerReclaim"/> of them (see <see cref="Reclaim"/>).
///   </para>
/// </remarks>
internal sealed partial class UploadBufferPool : IDisposable
{
    /// <summary>
    ///   The size of the smallest upload buffer, in bytes.
    /// </summary>
    public const int BufferSize = 4 << 20;

    /// <summary>
    ///   The size of the largest upload buffer the pool keeps, in bytes: the sizes are <see cref="BufferSize"/> times a power of 2.
    /// </summary>
    internal const int MaxClassSize = 64 << 20;

    /// <summary>
    ///   The bytes of free buffers kept: the default upload budget of a frame (64 MB), so that streaming at that budget
    ///   reuses its buffers instead of creating and destroying them.
    /// </summary>
    internal const long MaxFreeBytes = 64 << 20;

    // The size classes: BufferSize << index
    private static readonly int ClassCount = System.Numerics.BitOperations.Log2(MaxClassSize / BufferSize) + 1;

    /// <summary>
    ///   The buffers <see cref="Reclaim"/> destroys at most.
    /// </summary>
    internal const int MaxDestroyedPerReclaim = 4;

    private readonly GraphicsDevice device;

    // Under lockObject. Taken by the render thread and by the loading threads, and by nothing else between them.
    private readonly object lockObject = new();
    private readonly Stack<UploadBuffer>[] freeBuffers = new Stack<UploadBuffer>[ClassCount];
    private long freeBytes;
    private readonly List<(UploadBuffer Buffer, GpuSyncPoint SyncPoint)> retiredBuffers = [];
    private readonly HashSet<UploadBuffer> allBuffers = [];
    private readonly List<UploadBuffer> buffersToDestroy = [];

    public UploadBufferPool(GraphicsDevice device)
    {
        this.device = device;
        for (var i = 0; i < freeBuffers.Length; i++)
            freeBuffers[i] = new Stack<UploadBuffer>();
    }

    /// <summary>
    ///   Gets the number of upload buffers the pool created and did not destroy yet.
    /// </summary>
    public int BufferCount
    {
        get
        {
            lock (lockObject)
                return allBuffers.Count + buffersToDestroy.Count;
        }
    }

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

    /// <summary>
    ///   Retires upload buffers: the GPU reads them until a sync point. Clears <paramref name="buffers"/>.
    /// </summary>
    /// <param name="buffers">The buffers that the submission read.</param>
    /// <param name="syncPoint">
    ///   The sync point of the submission, or <see langword="default"/> for buffers that were never submitted.
    /// </param>
    public void Retire(List<UploadBuffer> buffers, GpuSyncPoint syncPoint)
    {
        if (buffers.Count == 0)
            return;

        lock (lockObject)
        {
            foreach (var buffer in buffers)
                retiredBuffers.Add((buffer, syncPoint));
        }
        buffers.Clear();
    }

    /// <summary>
    ///   Frees the retired buffers whose sync point is completed: the GPU no longer reads them. Destroys at most
    ///   <see cref="MaxDestroyedPerReclaim"/> of the buffers larger than <see cref="MaxClassSize"/> and of the free ones
    ///   beyond <see cref="MaxFreeBytes"/>, the largest first. Call at the end of a frame.
    /// </summary>
    public void Reclaim()
    {
        List<UploadBuffer> buffers = null;
        lock (lockObject)
        {
            ReclaimLocked();
            while ((buffers?.Count ?? 0) < MaxDestroyedPerReclaim)
            {
                UploadBuffer buffer;
                if (buffersToDestroy.Count > 0)
                {
                    buffer = buffersToDestroy[^1];
                    buffersToDestroy.RemoveAt(buffersToDestroy.Count - 1);
                }
                else if (freeBytes > MaxFreeBytes)
                {
                    var largest = Array.FindLastIndex(freeBuffers, stack => stack.Count > 0);
                    buffer = freeBuffers[largest].Pop();
                    freeBytes -= buffer.Size;
                    allBuffers.Remove(buffer);
                }
                else
                {
                    break;
                }
                (buffers ??= []).Add(buffer);
            }
        }

        // Outside the lock: the native calls take a while, and nothing else knows these buffers any more
        if (buffers is not null)
        {
            foreach (var buffer in buffers)
                DestroyBuffer(buffer);
        }
    }

    private UploadBuffer Acquire(int size)
    {
        // The smallest size class that holds the allocation, or none for a larger one
        var sizeClass = size <= MaxClassSize ? ClassOf(size) : -1;

        UploadBuffer buffer = null;
        lock (lockObject)
        {
            ReclaimLocked();
            if (sizeClass >= 0 && freeBuffers[sizeClass].TryPop(out buffer))
                freeBytes -= buffer.Size;
        }
        if (buffer is not null)
            return buffer;

        var newBuffer = CreateBuffer(sizeClass >= 0 ? BufferSize << sizeClass : size);
        lock (lockObject)
            allBuffers.Add(newBuffer);
        return newBuffer;
    }

    private static int ClassOf(long size)
    {
        var sizeClass = 0;
        while ((long) BufferSize << sizeClass < size)
            sizeClass++;
        return sizeClass;
    }

    private void ReclaimLocked()
    {
        for (int i = retiredBuffers.Count - 1; i >= 0; i--)
        {
            var (buffer, syncPoint) = retiredBuffers[i];
            if (!syncPoint.IsCompleted)
                continue;

            retiredBuffers.RemoveAt(i);
            if (buffer.Size <= MaxClassSize)
            {
                buffer.Reset();
                freeBuffers[ClassOf(buffer.Size)].Push(buffer);
                freeBytes += buffer.Size;
            }
            else
            {
                allBuffers.Remove(buffer);
                buffersToDestroy.Add(buffer);
            }
        }
    }

    /// <summary>
    ///   Destroys every upload buffer, also the ones users still hold. Call once the GPU is idle.
    /// </summary>
    public void Dispose()
    {
        lock (lockObject)
        {
            foreach (var buffer in buffersToDestroy)
                DestroyBuffer(buffer);
            foreach (var buffer in allBuffers)
                DestroyBuffer(buffer);
            buffersToDestroy.Clear();
            allBuffers.Clear();
            foreach (var stack in freeBuffers)
                stack.Clear();
            freeBytes = 0;
            retiredBuffers.Clear();
        }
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

        GraphicsDevice.UploadBuffers.Retire(uploadBuffers, syncPoint: default);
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
