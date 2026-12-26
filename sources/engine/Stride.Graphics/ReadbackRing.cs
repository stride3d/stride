// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Threading;

namespace Stride.Graphics;

/// <summary>
///   The read-back Buffers of a <see cref="TextureReadback"/> or a <see cref="BufferReadback"/>: each copy goes into a
///   Buffer of its own, so a new copy doesn't wait for the CPU to read the older ones.
/// </summary>
/// <remarks>
///   <para>
///     <see cref="Acquire"/>, <see cref="Recorded"/>, <see cref="Abandon"/> and <see cref="Dispose"/> run on the thread
///     that records the copies; the other members run on any thread, at the same time. A lock guards the copies, and a copy being read is neither unmapped nor reused.
///   </para>
///   <para>
///     On Direct3D 11 only the render thread maps a Buffer: it maps the newest copy the GPU has run at the start of each
///     frame and at <see cref="CommandList.Flush"/> (see <see cref="GraphicsDevice.MapCompletedReadbacks"/>), or when it
///     reads one itself. The other threads read the copies it mapped.
///   </para>
/// </remarks>
/// <typeparam name="TLayout">Where the data of a copy lies in its Buffer.</typeparam>
internal sealed unsafe class ReadbackRing<TLayout> : IDisposable
#if STRIDE_GRAPHICS_API_DIRECT3D11
    , GraphicsDevice.IInFlightReadback
#endif
{
    internal sealed class Slot : ReadbackSlot
    {
        public TLayout Layout;
    }

    private readonly object lockObject = new();
    private readonly GraphicsDevice device;
    private readonly int capacity;
    private readonly string name;
    // The oldest copy first
    private readonly List<Slot> slots = [];
    // The copy that IsReady or the layout of the reader found last, which the next TryBeginRead reads
    private Slot pinned;
    private bool disposed;
#if STRIDE_GRAPHICS_API_DIRECT3D11
    // In the device's list of read-backs to map; only the render thread uses it
    private bool inFlight;
#endif

    public ReadbackRing(GraphicsDevice device, int capacity, string name)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        this.device = device;
        this.capacity = capacity;
        this.name = name;
    }

    /// <summary>
    ///   Finds the newest copy this thread can read, which the next <see cref="TryBeginRead"/> gives.
    /// </summary>
    /// <param name="layout">
    ///   The layout of that copy; without one, the layout of the last recorded copy, or <see langword="default"/>.
    /// </param>
    /// <returns><see langword="true"/> if a copy can be read.</returns>
    public bool Pin(out TLayout layout)
    {
        lock (lockObject)
        {
            pinned = NewestReadable();
            var slot = pinned ?? LastRecorded();
            layout = slot is null ? default : slot.Layout;
            return pinned is not null;
        }
    }

    /// <summary>
    ///   Starts to read the copy <see cref="Pin"/> found last, else the newest copy this thread can read. End the read
    ///   with <see cref="EndRead"/>.
    /// </summary>
    /// <param name="slot">The copy to read, mapped in <see cref="Slot.Memory"/>; <see langword="null"/> if none can be read.</param>
    /// <param name="lastLayout">Without a copy to read, the layout of the last recorded copy, or <see langword="default"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="slot"/> can be read.</returns>
    public bool TryBeginRead(out Slot slot, out TLayout lastLayout)
    {
        lock (lockObject)
        {
            slot = pinned ?? NewestReadable();
            pinned = null;
            if (slot is null)
            {
                lastLayout = LastRecorded() is { } last ? last.Layout : default;
                return false;
            }

            lastLayout = slot.Layout;
            Map(slot);
            slot.Readers++;
            return true;
        }
    }

    /// <summary>
    ///   Ends a read that <see cref="TryBeginRead"/> started.
    /// </summary>
    public void EndRead(Slot slot)
    {
        lock (lockObject)
            slot.Readers--;
    }

    /// <summary>
    ///   Gets the Buffer of a new copy, of at least <paramref name="size"/> bytes. Call <see cref="Recorded"/> once the copy
    ///   is recorded, or <see cref="Abandon"/> if it fails.
    /// </summary>
    /// <remarks>
    ///   It takes the Buffer of a completed copy older than the newest one, which is read no more, or a new Buffer up to
    ///   the capacity of the ring. Past it, the oldest copy is dropped: the GPU writes the new one after it. A copy another
    ///   thread is reading is kept.
    /// </remarks>
    public Slot Acquire(long size)
    {
        lock (lockObject)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            var newestCompleted = NewestCompleted();
            var index = slots.FindIndex(slot => slot != newestCompleted && slot.Readers == 0 && slot.IsCompleted(device));
            if (index < 0 && slots.Count >= capacity)
                index = slots.FindIndex(slot => slot != newestCompleted && slot.Readers == 0);

            Slot acquired;
            if (index < 0)
            {
                // Below the capacity, or every other copy is being read
                acquired = new Slot();
            }
            else
            {
                acquired = slots[index];
                slots.RemoveAt(index);
                if (acquired == pinned)
                    pinned = null;
                acquired.Unmap();
            }

            if (acquired.Buffer is null || acquired.Buffer.SizeInBytes < size)
            {
                acquired.Buffer?.Dispose();
                acquired.Buffer = Buffer.Readback.New(device, checked((int) Math.Max(size, 1)));
                acquired.Buffer.Name = name;
            }
            acquired.Layout = default;
            acquired.Recorded = false;
            acquired.Completed = false;
            slots.Add(acquired);
            return acquired;
        }
    }

    /// <summary>
    ///   Records that the copy into a Buffer that <see cref="Acquire"/> gave is recorded, at <paramref name="layout"/>.
    /// </summary>
    public void Recorded(Slot slot, TLayout layout)
    {
        lock (lockObject)
        {
            slot.Layout = layout;
            slot.Recorded = true;
        }

#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (!inFlight)
        {
            inFlight = true;
            device.AddInFlightReadback(this);
        }
#endif
    }

    /// <summary>
    ///   Forgets a copy that <see cref="Acquire"/> gave and that failed to record.
    /// </summary>
    public void Abandon(Slot slot)
    {
        lock (lockObject)
            slots.Remove(slot);
        slot.Buffer.Dispose();
    }

    /// <summary>
    ///   Submits the last copy when <paramref name="commandList"/> still records it, and waits until
    ///   <see cref="TryBeginRead"/> can read it on this thread.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///   Nothing was copied, or the Command List that records the last copy was closed without being submitted.
    /// </exception>
    public void WaitForLast(CommandList commandList, string api)
    {
        Slot last;
        lock (lockObject)
        {
            last = LastRecorded() ?? throw new InvalidOperationException("Nothing was copied.");
            if (IsReadable(last))
                return;
        }

        using var stall = GpuStalls.Begin(device, api, "Check IsReady in a later frame instead.");
#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (!device.IsRenderThread)
        {
            // The render thread maps it at the start of a frame or at a Flush
            lock (lockObject)
            {
                while (!disposed && last.Memory is null && slots.Contains(last) && !HasNewerMapped(last))
                    Monitor.Wait(lockObject);
            }
            return;
        }
#endif
        // The recording thread is the only one that reuses a slot: the last one stays the last
        commandList.SubmitWritesOf(last.Buffer);
        last.Buffer.WaitForGpuWrites();

        lock (lockObject)
        {
            // Without a fence, the map on Direct3D 11 waits for the GPU
            if (slots.Contains(last))
                Map(last);
        }
    }

    // Whether this thread can read the copy of a slot now
    private bool IsReadable(Slot slot)
    {
        if (!slot.IsCompleted(device))
            return false;
#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (!device.IsRenderThread)
            return slot.Memory is not null;
#endif
        return true;
    }

    /// <summary>
    ///   Releases the Buffers. Call it once no other thread uses the ring.
    /// </summary>
    public void Dispose()
    {
        lock (lockObject)
        {
            if (disposed)
                return;
            disposed = true;

            foreach (var slot in slots)
            {
                slot.Unmap();
                slot.Buffer.Dispose();
            }
            slots.Clear();
            pinned = null;
            Monitor.PulseAll(lockObject);
        }

#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (inFlight)
            device.RemoveInFlightReadback(this);
#endif
    }

#if STRIDE_GRAPHICS_API_DIRECT3D11
    /// <inheritdoc/>
    bool GraphicsDevice.IInFlightReadback.MapCompletedCopies()
    {
        lock (lockObject)
        {
            if (disposed || slots.Count == 0)
            {
                inFlight = false;
                return true;
            }

            // The older copies are read no more: their Buffers wait unmapped for the next copies
            var newest = NewestCompleted();
            if (newest is not null)
            {
                Map(newest);
                foreach (var slot in slots)
                {
                    if (slot == newest)
                        break;
                    if (slot.Readers == 0)
                        slot.Unmap();
                }
            }

            var allMapped = newest == slots[^1];
            inFlight = !allMapped;
            return allMapped;
        }
    }

    // Whether a copy newer than slot is mapped: a reader then reads that one
    private bool HasNewerMapped(Slot slot)
    {
        for (int i = slots.Count - 1; i >= 0 && slots[i] != slot; i--)
        {
            if (slots[i].Memory is not null)
                return true;
        }
        return false;
    }
#endif

    private Slot LastRecorded()
    {
        for (int i = slots.Count - 1; i >= 0; i--)
        {
            if (slots[i].Recorded)
                return slots[i];
        }
        return null;
    }

    private Slot NewestCompleted()
    {
        for (int i = slots.Count - 1; i >= 0; i--)
        {
            if (slots[i].IsCompleted(device))
                return slots[i];
        }
        return null;
    }

    // The newest copy this thread can read: on Direct3D 11, only the render thread maps
    private Slot NewestReadable()
    {
#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (!device.IsRenderThread)
        {
            for (int i = slots.Count - 1; i >= 0; i--)
            {
                if (slots[i].Memory is not null)
                    return slots[i];
            }
            return null;
        }
#endif
        var newest = NewestCompleted();
        if (newest is not null)
            Map(newest);
        return newest;
    }

    // Maps the Buffer of a completed copy, if not mapped yet; on Direct3D 11 on the render thread
    private void Map(Slot slot)
    {
        slot.Map();
        Monitor.PulseAll(lockObject);
    }
}
