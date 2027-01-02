// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;

namespace Stride.Graphics;

public partial class Buffer
{
    /// <summary>
    ///   The number of frames a retired native allocation the GPU is done with may wait to be reused before it is destroyed.
    /// </summary>
    private const int MaxFreeAllocationAgeInFrames = 2 * GraphicsDevice.MaxFramesInFlight;

    // Allocations replaced by a rename, oldest first, each with the last frame whose commands may use it
    private readonly Queue<(ulong Frame, NativeAllocation Allocation)> retiredAllocations = new();

    /// <summary>
    ///   The number of native allocations this Buffer created.
    /// </summary>
    internal int NativeAllocationCount;

    /// <summary>
    ///   The number of retired native allocations the Buffer keeps for reuse.
    /// </summary>
    internal int RetiredAllocationCount
    {
        get
        {
            lock (retiredAllocations)
            {
                return retiredAllocations.Count;
            }
        }
    }

    /// <summary>
    ///   Gives the Buffer other native memory with undefined contents, so that commands already recorded or in flight keep
    ///   reading the old memory.
    /// </summary>
    /// <remarks>
    ///   The old memory is reused by a later rename once the GPU is done with it.
    /// </remarks>
    internal void Rename()
    {
        bool needsNewAllocation;

        lock (retiredAllocations)
        {
            // The GPU is done with the old memory when the current frame completes
            var current = (GraphicsDevice.Frames.CurrentFrame, CurrentAllocation);

            needsNewAllocation = retiredAllocations.Count == 0 || !GraphicsDevice.Frames.IsCompleted(retiredAllocations.Peek().Frame);
            if (needsNewAllocation)
            {
                CurrentAllocation = default;
                GraphicsDevice.RegisterBufferMemoryUsage(SizeInBytes);
            }
            else
            {
                CurrentAllocation = retiredAllocations.Dequeue().Allocation;
                WriteSyncPoint = default;
                OrphanPendingUpload();
            }

            retiredAllocations.Enqueue(current);

            if (retiredAllocations.Count == 1)
                GraphicsDevice.AddBufferWithRetiredAllocations(this);

            if (!needsNewAllocation)
                TrimFreeAllocationsLocked();
        }

        if (needsNewAllocation)
            CreateAllocation();
    }

    /// <summary>
    ///   Destroys the retired native allocations that stayed free for long: they are surplus, left by a burst of renames.
    /// </summary>
    /// <remarks>
    ///   The oldest retired allocations are reused first.
    /// </remarks>
    internal void TrimFreeAllocations()
    {
        lock (retiredAllocations)
        {
            TrimFreeAllocationsLocked();
        }
    }

    private void TrimFreeAllocationsLocked()
    {
        var trimmed = false;
        while (retiredAllocations.Count > 0)
        {
            var (frame, allocation) = retiredAllocations.Peek();
            if (frame + MaxFreeAllocationAgeInFrames >= GraphicsDevice.Frames.LastCompletedFrame)
                break;

            retiredAllocations.Dequeue();
            CollectAllocation(allocation);
            GraphicsDevice.RegisterBufferMemoryUsage(-SizeInBytes);
            trimmed = true;
        }

        if (trimmed && retiredAllocations.Count == 0)
            GraphicsDevice.RemoveBufferWithRetiredAllocations(this);
    }

    /// <summary>
    ///   Hands all the retired native allocations to the device, to destroy once the GPU is done with them.
    /// </summary>
    private void CollectRetiredAllocations()
    {
        lock (retiredAllocations)
        {
            if (retiredAllocations.Count == 0)
                return;

            GraphicsDevice.RegisterBufferMemoryUsage(-(long) SizeInBytes * retiredAllocations.Count);
            GraphicsDevice.RemoveBufferWithRetiredAllocations(this);

            while (retiredAllocations.Count > 0)
                CollectAllocation(retiredAllocations.Dequeue().Allocation);
        }
    }
}

public partial class GraphicsDevice
{
    // Buffers that hold retired native allocations, so that the idle ones are trimmed once per frame
    private readonly HashSet<Buffer> buffersWithRetiredAllocations = new();
    private readonly List<Buffer> buffersToTrim = new();

    internal void AddBufferWithRetiredAllocations(Buffer buffer)
    {
        lock (buffersWithRetiredAllocations)
        {
            buffersWithRetiredAllocations.Add(buffer);
        }
    }

    internal void RemoveBufferWithRetiredAllocations(Buffer buffer)
    {
        lock (buffersWithRetiredAllocations)
        {
            buffersWithRetiredAllocations.Remove(buffer);
        }
    }

    // Called once per frame: the buffers are trimmed outside the registry lock, as they take their own lock then the registry's
    private void TrimRetiredBufferAllocations()
    {
        lock (buffersWithRetiredAllocations)
        {
            if (buffersWithRetiredAllocations.Count == 0)
                return;

            buffersToTrim.AddRange(buffersWithRetiredAllocations);
        }

        foreach (var buffer in buffersToTrim)
        {
            buffer.TrimFreeAllocations();
        }
        buffersToTrim.Clear();
    }
}

#endif
