// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if !STRIDE_GRAPHICS_API_NULL

using System;
using System.Collections.Generic;
using System.Numerics;

namespace Stride.Graphics;

/// <summary>
///   A buffer of a <see cref="SizeClassBufferPool{TBuffer, TRetirement}"/>.
/// </summary>
internal interface IPooledBuffer
{
    /// <summary>
    ///   Gets the size of the buffer, in bytes.
    /// </summary>
    int Size { get; }

    /// <summary>
    ///   Makes the whole buffer available again.
    /// </summary>
    void Reset();
}

/// <summary>
///   Buffers that their users fill and the GPU reads: the free ones, and the ones retired until the GPU no longer reads them.
/// </summary>
/// <remarks>
///   <para>
///     A buffer has the smallest size of the pool, or that size times a power of 2 up to <see cref="MaxClassSize"/> for a
///     larger allocation, so that a later allocation of a similar size reuses it. An allocation larger than that gets a
///     buffer of its own size, which is destroyed instead of kept: it would hold more memory than the pool keeps. The free
///     buffers beyond <see cref="MaxFreeBytes"/> are destroyed too.
///   </para>
///   <para>
///     Destroying a buffer takes a while (0.3 to 0.5 ms on Direct3D 12), and a load can leave many: an allocation never
///     destroys, so that the work of a frame doesn't pay for the load before it. The end of each frame destroys at most
///     <see cref="MaxDestroyedPerReclaim"/> of them (see <see cref="Reclaim"/>).
///   </para>
/// </remarks>
/// <typeparam name="TBuffer">The type of the buffers.</typeparam>
/// <typeparam name="TRetirement">What a retired buffer waits for before it is free again, such as a sync point or a frame.</typeparam>
/// <param name="smallestSize">The size of the smallest buffer, in bytes: <see cref="MaxClassSize"/> divided by a power of 2.</param>
internal abstract class SizeClassBufferPool<TBuffer, TRetirement>(int smallestSize) : IDisposable where TBuffer : class, IPooledBuffer
{
    /// <summary>
    ///   The size of the largest buffer the pool keeps, in bytes.
    /// </summary>
    internal const int MaxClassSize = 64 << 20;

    /// <summary>
    ///   The bytes of free buffers kept: the default upload budget of a frame (64 MB), so that streaming at that budget
    ///   reuses its upload buffers instead of creating and destroying them.
    /// </summary>
    internal const long MaxFreeBytes = 64 << 20;

    /// <summary>
    ///   The buffers <see cref="Reclaim"/> destroys at most.
    /// </summary>
    internal const int MaxDestroyedPerReclaim = 4;

    // Under lockObject
    private readonly object lockObject = new();
    // The free buffers of each size class: smallestSize << index
    private readonly Stack<TBuffer>[] freeBuffers = CreateStacks(BitOperations.Log2((uint) (MaxClassSize / smallestSize)) + 1);
    private long freeBytes;
    private readonly List<(TBuffer Buffer, TRetirement Retirement)> retiredBuffers = [];
    private readonly HashSet<TBuffer> allBuffers = [];
    private readonly List<TBuffer> buffersToDestroy = [];
    private bool disposed;

    private static Stack<TBuffer>[] CreateStacks(int count)
    {
        var stacks = new Stack<TBuffer>[count];
        for (var i = 0; i < stacks.Length; i++)
            stacks[i] = new Stack<TBuffer>();
        return stacks;
    }

    /// <summary>
    ///   Gets the number of buffers the pool created and did not destroy yet.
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
    ///   Creates a buffer.
    /// </summary>
    /// <param name="size">The size of the buffer, in bytes.</param>
    protected abstract TBuffer CreateBuffer(int size);

    /// <summary>
    ///   Destroys a buffer that nothing uses any more.
    /// </summary>
    protected abstract void DestroyBuffer(TBuffer buffer);

    /// <summary>
    ///   Gets a value indicating whether the GPU no longer reads a buffer retired until <paramref name="retirement"/>.
    /// </summary>
    protected abstract bool IsCompleted(TRetirement retirement);

    /// <summary>
    ///   Gets a free buffer of the smallest size class that holds an allocation, or a new one.
    /// </summary>
    /// <param name="size">The size of the allocation, in bytes.</param>
    public TBuffer Acquire(int size)
    {
        // The smallest size class that holds the allocation, or none for a larger one
        var sizeClass = size <= MaxClassSize ? ClassOf(size) : -1;

        TBuffer buffer = null;
        lock (lockObject)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            ReclaimLocked();
            if (sizeClass >= 0 && freeBuffers[sizeClass].TryPop(out buffer))
                freeBytes -= buffer.Size;
        }
        if (buffer is not null)
            return buffer;

        var newBuffer = CreateBuffer(sizeClass >= 0 ? smallestSize << sizeClass : size);
        lock (lockObject)
            allBuffers.Add(newBuffer);
        return newBuffer;
    }

    /// <summary>
    ///   Retires buffers: the GPU reads them until <paramref name="retirement"/>. Clears <paramref name="buffers"/>.
    /// </summary>
    /// <param name="buffers">The buffers.</param>
    /// <param name="retirement">What the buffers wait for before they are free again.</param>
    public void Retire(List<TBuffer> buffers, TRetirement retirement)
    {
        if (buffers.Count == 0)
            return;

        lock (lockObject)
        {
            // Once disposed, the pool destroyed them already
            if (!disposed)
            {
                foreach (var buffer in buffers)
                    retiredBuffers.Add((buffer, retirement));
            }
        }
        buffers.Clear();
    }

    /// <summary>
    ///   Frees the retired buffers the GPU no longer reads. Destroys at most <see cref="MaxDestroyedPerReclaim"/> of the
    ///   buffers larger than <see cref="MaxClassSize"/> and of the free ones beyond <see cref="MaxFreeBytes"/>, the largest
    ///   first. Call at the end of a frame.
    /// </summary>
    public void Reclaim()
    {
        List<TBuffer> buffers = null;
        lock (lockObject)
        {
            ReclaimLocked();
            while ((buffers?.Count ?? 0) < MaxDestroyedPerReclaim)
            {
                TBuffer buffer;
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

    private int ClassOf(long size)
    {
        var sizeClass = 0;
        while ((long) smallestSize << sizeClass < size)
            sizeClass++;
        return sizeClass;
    }

    private void ReclaimLocked()
    {
        for (int i = retiredBuffers.Count - 1; i >= 0; i--)
        {
            var (buffer, retirement) = retiredBuffers[i];
            if (!IsCompleted(retirement))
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
    ///   Destroys every buffer, also the ones users still hold. Call once the GPU is idle.
    /// </summary>
    public void Dispose()
    {
        lock (lockObject)
        {
            disposed = true;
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

#endif
