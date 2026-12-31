// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Threading;

using Stride.Core;

namespace Stride.Graphics;

/// <summary>
///   A read-back Buffer the GPU copies into and the CPU reads: the state the read-back rings and the pool of
///   <see cref="GraphicsDevice"/> share. The owner guards it with its lock.
/// </summary>
internal unsafe class ReadbackSlot
{
    public Buffer Buffer;

    // The copy is recorded: until then, the Buffer holds nothing to read
    public bool Recorded;

    // The GPU has run the copy: once true, it stays true until the slot is reused
    public bool Completed;

    // The memory of the Buffer while it is mapped
    public byte* Memory;

    // The slot mapped the Buffer, and unmaps it; a Buffer mapped before by someone else stays mapped
    public bool OwnsMapping;

    // The threads that copy out of Memory now
    public int Readers;

    /// <summary>
    ///   Gets a value indicating whether the GPU has run the copy. It never waits.
    /// </summary>
    public bool IsCompleted(GraphicsDevice device)
    {
        if (!Recorded)
            return false;
        if (!Completed)
        {
            var buffer = Buffer;
#if STRIDE_GRAPHICS_API_DIRECT3D11
            Completed = device.GraphicsFence is not null
                ? Volatile.Read(ref buffer.UpdatingRecording) == 0 && buffer.WriteSyncPoint.IsCompleted
                // Without a fence, the render thread asks the Buffer, with D3D11_MAP_FLAG_DO_NOT_WAIT
                : Memory is not null || device.IsRenderThread && buffer.WaitUntilReadable(doNotWait: true);
#elif STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
            // Cleared once the submission set the sync point
            Completed = Volatile.Read(ref buffer.UpdatingRecording) == 0 && buffer.WriteSyncPoint.IsCompleted;
#else
            Completed = true;
#endif
        }
        return Completed;
    }

    /// <summary>
    ///   Maps the Buffer of a completed copy, if not mapped yet; on Direct3D 11 on the render thread only. The caller pulses
    ///   its lock for the threads that wait for a mapped copy.
    /// </summary>
    public void Map()
    {
        if (Memory is not null)
            return;

        OwnsMapping = !Buffer.IsMapped;
        fixed (byte* memory = Buffer.MapMemory())
            Memory = memory;
        Completed = true;
    }

    /// <summary>
    ///   Unmaps the Buffer, if the slot mapped it; on Direct3D 11 on the render thread only.
    /// </summary>
    public void Unmap()
    {
        if (Memory is null)
            return;

        // The mapping ended with the Buffer when the device was disposed first
        if (OwnsMapping && Buffer.IsMapped)
            Buffer.Unmap();
        Memory = null;
        OwnsMapping = false;
    }

    /// <summary>
    ///   Copies the rows of a footprint into CPU memory without padding, the last row first when <paramref name="isFlipped"/>,
    ///   up to the length of <paramref name="destination"/>.
    /// </summary>
    public static void CopyRows(byte* buffer, TextureFootprint footprint, Span<byte> destination, bool isFlipped)
    {
        var source = buffer + footprint.Offset;
        var written = 0;
        fixed (byte* target = destination)
        {
            for (int slice = 0; slice < footprint.Depth && written < destination.Length; slice++)
            {
                for (int row = 0; row < footprint.RowCount && written < destination.Length; row++)
                {
                    var sourceRow = isFlipped ? footprint.RowCount - 1 - row : row;
                    var length = Math.Min(footprint.RowSize, destination.Length - written);
                    MemoryUtilities.CopyWithAlignmentFallback(target + written, source + slice * footprint.SlicePitch + (long) sourceRow * footprint.RowPitch, (uint) length);
                    written += length;
                }
            }
        }
    }
}
