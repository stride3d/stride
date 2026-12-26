// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace Stride.Graphics;

/// <summary>
///   The read-back Buffers of the <see cref="PendingReadback{T}"/> and <see cref="PendingImageReadback"/> of a
///   <see cref="GraphicsDevice"/>, grouped by size, powers of two from 256 bytes.
/// </summary>
/// <remarks>
///   <para>
///     A read-back takes a slot, and gives it back once read. A pending read-back holds the index of its slot and the
///     generation of the slot when it took it: a read bumps the generation, so a copy of the struct reads only once.
///     A slot nobody reads is taken back <see cref="ExpiryFrames"/> frames after its copy.
///   </para>
///   <para>
///     <see cref="Acquire"/>, <see cref="Borrow"/>, <see cref="Recorded"/> and <see cref="Abandon"/> run on the thread
///     that records the copy; reads run on any thread. A lock guards the slots. On Direct3D 11 only the render thread maps
///     a Buffer: it maps the copies the GPU has run at the start of each frame and at <see cref="CommandList.Flush"/>.
///   </para>
/// </remarks>
internal sealed unsafe class ReadbackPool : IDisposable
#if STRIDE_GRAPHICS_API_DIRECT3D11
    , GraphicsDevice.IInFlightReadback
#endif
{
    /// <summary>
    ///   The number of frames after which a slot nobody reads is taken back.
    /// </summary>
    public const int ExpiryFrames = 8;

    // A free Buffer unused for that many frames is released
    private const int TrimFrames = 120;

    private const int MinSizeLog2 = 8;

    internal sealed class Slot : ReadbackSlot
    {
        public int Index;

        // The size of the Buffer is 256 << SizeClass; -1 for a Buffer of the caller (a CpuAccess.Read one)
        public int SizeClass;

        // The read-back that holds this generation reads the slot; starts at 1, so that default(PendingReadback) never does
        public int Generation = 1;

        // The generation that expired last, to tell an expired read-back from one read already
        public int ExpiredGeneration;

        public bool InUse;

        // Taken back while the GPU may still copy into it: free once the copy completed
        public bool Expired;

        // Free once the threads that wait for it are done
        public bool FreeWhenNoWaiter;

        public int Waiters;
        public CommandList CommandList;
        public long Frame;

        public TextureFootprint Footprint;
        public bool IsFlipped;

        // A read-back of a whole Texture into an Image: one footprint per subresource
        public bool IsImage;
        public TextureFootprint[] Footprints;
        public TextureDescription ImageDescription;
    }

    private readonly object lockObject = new();
    private readonly GraphicsDevice device;
    private readonly List<Slot> slots = [];
    private readonly List<Stack<Slot>> free = [];
    private readonly Stack<Slot> freeBorrowed = new();
    private readonly List<Slot> inUse = [];
    // Borrowed Buffers read on another thread than the render thread, which the render thread unmaps (Direct3D 11)
    private readonly List<Slot> toUnmap = [];
    private bool disposed;
#if STRIDE_GRAPHICS_API_DIRECT3D11
    // In the device's list of read-backs to map; only the render thread uses it
    private bool inFlight;
#endif

    public ReadbackPool(GraphicsDevice device)
    {
        this.device = device;
    }

    /// <summary>
    ///   Takes a slot with a Buffer of at least <paramref name="size"/> bytes, for a copy that
    ///   <paramref name="commandList"/> records. Call <see cref="Recorded"/> once the copy is recorded, or
    ///   <see cref="Abandon"/> if it fails.
    /// </summary>
    public Slot Acquire(long size, CommandList commandList)
    {
        var sizeClass = Math.Max(0, BitOperations.Log2(BitOperations.RoundUpToPowerOf2((ulong) Math.Max(size, 1))) - MinSizeLog2);
        lock (lockObject)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            while (free.Count <= sizeClass)
                free.Add(new Stack<Slot>());
            if (!free[sizeClass].TryPop(out var slot))
            {
                slot = new Slot { Index = slots.Count, SizeClass = sizeClass };
                slots.Add(slot);
            }

            // Mapped by its last read; on Direct3D 11 this is the render thread
            slot.Unmap();
            if (slot.Buffer is null)
            {
                slot.Buffer = Buffer.Readback.New(device, checked(1 << (sizeClass + MinSizeLog2)));
                slot.Buffer.Name = nameof(PendingReadback<byte>);
            }
            Take(slot, commandList);
            return slot;
        }
    }

    /// <summary>
    ///   Takes a slot that reads a <see cref="CpuAccess.Read"/> Buffer of the caller in place, once the GPU has run the
    ///   copies into it. It is recorded already.
    /// </summary>
    public Slot Borrow(Buffer buffer, CommandList commandList)
    {
        lock (lockObject)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            if (!freeBorrowed.TryPop(out var slot))
            {
                slot = new Slot { Index = slots.Count, SizeClass = -1 };
                slots.Add(slot);
            }
            slot.Buffer = buffer;
            Take(slot, commandList);
            return slot;
        }
    }

    private void Take(Slot slot, CommandList commandList)
    {
        slot.InUse = true;
        slot.Recorded = false;
        slot.Completed = false;
        slot.Expired = false;
        slot.FreeWhenNoWaiter = false;
        slot.IsImage = false;
        slot.IsFlipped = false;
        slot.CommandList = commandList;
        slot.Frame = device.FrameNumber;
        inUse.Add(slot);
    }

    /// <summary>
    ///   Records that the copy into the Buffer of a slot is recorded, with the texels at <paramref name="footprint"/>.
    /// </summary>
    /// <returns>The generation a pending read-back of the slot holds.</returns>
    public int Recorded(Slot slot, TextureFootprint footprint, bool isFlipped = false)
    {
        lock (lockObject)
        {
            slot.Footprint = footprint;
            slot.IsFlipped = isFlipped;
            slot.Recorded = true;
        }
        AddInFlight();
        return slot.Generation;
    }

    /// <summary>
    ///   Records that the copies of every subresource of a Texture into the Buffer of a slot are recorded, for an Image.
    /// </summary>
    /// <returns>The generation a pending read-back of the slot holds.</returns>
    public int RecordedImage(Slot slot, TextureDescription description, ReadOnlySpan<TextureFootprint> footprints, bool isFlipped)
    {
        lock (lockObject)
        {
            if (slot.Footprints is null || slot.Footprints.Length < footprints.Length)
                slot.Footprints = new TextureFootprint[footprints.Length];
            footprints.CopyTo(slot.Footprints);
            slot.ImageDescription = description;
            slot.IsImage = true;
            slot.IsFlipped = isFlipped;
            slot.Recorded = true;
        }
        AddInFlight();
        return slot.Generation;
    }

    /// <summary>
    ///   Gives back a slot whose copy failed to record.
    /// </summary>
    public void Abandon(Slot slot)
    {
        lock (lockObject)
            Free(slot);
    }

    private void AddInFlight()
    {
#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (!inFlight)
        {
            inFlight = true;
            device.AddInFlightReadback(this);
        }
#endif
    }

    /// <summary>
    ///   Gets a value indicating whether the copy of a read-back can be read without waiting. It never waits.
    /// </summary>
    public bool IsCompleted(int index, int generation)
    {
        lock (lockObject)
            return IsReadable(Validate(index, generation));
    }

    /// <summary>
    ///   Copies the data of a read-back if the GPU has run its copy, and gives its slot back. It never waits.
    /// </summary>
    /// <returns><see langword="true"/> if the data was copied; <see langword="false"/> if the copy is not completed yet.</returns>
    public bool TryRead(int index, int generation, Span<byte> destination)
    {
        Slot slot;
        lock (lockObject)
        {
            slot = Validate(index, generation);
            CheckDestination(slot, destination);
            if (!IsReadable(slot))
                return false;
            Claim(slot);
        }
        CopyOut(slot, destination);
        return true;
    }

    /// <summary>
    ///   Waits until the GPU has run the copy of a read-back, copies its data, and gives its slot back.
    /// </summary>
    public void Wait(int index, int generation, Span<byte> destination)
    {
        Slot slot;
        lock (lockObject)
        {
            slot = Validate(index, generation);
            CheckDestination(slot, destination);
        }
        WaitAndClaim(slot, generation);
        CopyOut(slot, destination);
    }

    /// <summary>
    ///   Waits until the GPU has run the copies of an image read-back, copies them into a new <see cref="Image"/>, and gives
    ///   its slot back.
    /// </summary>
    public Image WaitImage(int index, int generation)
    {
        Slot slot;
        lock (lockObject)
            slot = Validate(index, generation);
        WaitAndClaim(slot, generation);

        try
        {
            var image = Image.New(slot.ImageDescription);
            try
            {
                var description = slot.ImageDescription;
                for (int arrayIndex = 0; arrayIndex < description.ArraySize; arrayIndex++)
                {
                    for (int mipLevel = 0; mipLevel < description.MipLevelCount; mipLevel++)
                    {
                        // An Image has a pixel buffer per depth slice of a 3D Texture
                        var footprint = slot.Footprints[arrayIndex * description.MipLevelCount + mipLevel];
                        for (int depthSlice = 0; depthSlice < footprint.Depth; depthSlice++)
                        {
                            var pixelBuffer = image.PixelBuffer[arrayIndex, depthSlice, mipLevel];
                            var sliceFootprint = footprint with { Offset = footprint.Offset + depthSlice * footprint.SlicePitch, Depth = 1 };
                            ReadbackSlot.CopyRows(slot.Memory, sliceFootprint, new Span<byte>((byte*) pixelBuffer.DataPointer, pixelBuffer.BufferStride), slot.IsFlipped);
                        }
                    }
                }
            }
            catch
            {
                image.Dispose();
                throw;
            }
            return image;
        }
        finally
        {
            EndRead(slot);
        }
    }

    // Waits for the copy, then claims the slot for this thread; the slot is not taken back while a thread waits for it
    private void WaitAndClaim(Slot slot, int generation)
    {
        lock (lockObject)
        {
            if (IsReadable(slot))
            {
                Claim(slot);
                return;
            }
            slot.Waiters++;
        }

        try
        {
            using (GpuStalls.Begin(device, "PendingReadback.Wait", "Check IsCompleted in a later frame, or read each frame with a BufferReadback or a TextureReadback."))
                WaitForCopy(slot);
        }
        finally
        {
            lock (lockObject)
            {
                slot.Waiters--;
                if (slot.Waiters == 0 && slot.FreeWhenNoWaiter)
                    Free(slot);
            }
        }

        lock (lockObject)
        {
            // Another thread read it meanwhile
            if (slot.Generation != generation)
                throw ReadAlready();
            Claim(slot);
        }
    }

    private void WaitForCopy(Slot slot)
    {
#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (!device.IsRenderThread)
        {
            // The render thread maps it at the start of a frame or at a Flush
            lock (lockObject)
            {
                while (!disposed && slot.Memory is null)
                    Monitor.Wait(lockObject);
                ObjectDisposedException.ThrowIf(disposed, this);
            }
            return;
        }
#endif
        slot.CommandList?.SubmitWritesOf(slot.Buffer);
        slot.Buffer.WaitForGpuWrites();

        lock (lockObject)
        {
            // Without a fence, the map on Direct3D 11 waits for the GPU
            slot.Map();
            Monitor.PulseAll(lockObject);
        }
    }

    // A read starts: the slot is the reader's; later reads of the same generation throw
    private void Claim(Slot slot)
    {
        slot.Map();
        Monitor.PulseAll(lockObject);
        slot.Generation++;
        slot.Readers++;
    }

    // Copies out of a claimed slot without the lock, then gives the slot back
    private void CopyOut(Slot slot, Span<byte> destination)
    {
        try
        {
            ReadbackSlot.CopyRows(slot.Memory, slot.Footprint, destination, slot.IsFlipped);
        }
        finally
        {
            EndRead(slot);
        }
    }

    private void EndRead(Slot slot)
    {
        lock (lockObject)
        {
            slot.Readers--;
            Free(slot);
        }
    }

    // Gives a slot back once nobody reads it; under the lock
    private void Free(Slot slot)
    {
        if (!slot.InUse)
            return;
        if (slot.Waiters > 0)
        {
            slot.FreeWhenNoWaiter = true;
            return;
        }

        slot.InUse = false;
        slot.CommandList = null;
        slot.Frame = device.FrameNumber;
        inUse.Remove(slot);

        if (slot.SizeClass >= 0)
        {
            free[slot.SizeClass].Push(slot);
            return;
        }

        // The Buffer of the caller: unmap it if the slot mapped it
        if (slot.Memory is not null && slot.OwnsMapping && !CanMapHere())
        {
            toUnmap.Add(slot);
            return;
        }
        slot.Unmap();
        slot.Buffer = null;
        freeBorrowed.Push(slot);
    }

    private bool CanMapHere()
    {
#if STRIDE_GRAPHICS_API_DIRECT3D11
        return device.IsRenderThread;
#else
        return true;
#endif
    }

    private bool IsReadable(Slot slot)
    {
        if (!slot.IsCompleted(device))
            return false;
#if STRIDE_GRAPHICS_API_DIRECT3D11
        // Only the render thread maps
        if (!device.IsRenderThread)
            return slot.Memory is not null;
#endif
        return true;
    }

    private Slot Validate(int index, int generation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var slot = slots[index];
        if (slot.Generation != generation)
        {
            throw generation == slot.ExpiredGeneration
                ? new InvalidOperationException($"The read-back expired: nobody read it within {ExpiryFrames} frames of its copy, and its memory went back to the pool.")
                : ReadAlready();
        }
        return slot;
    }

    private static InvalidOperationException ReadAlready()
        => new("The read-back was read already: a pending read-back gives its data once, to the first Wait or TryGetData that gets it.");

    private static void CheckDestination(Slot slot, Span<byte> destination)
    {
        if (destination.Length < slot.Footprint.TightSize)
            throw new ArgumentException($"The destination holds {destination.Length} bytes; the read-back has {slot.Footprint.TightSize}.", nameof(destination));
    }

    /// <summary>
    ///   Takes back the slots nobody read for <see cref="ExpiryFrames"/> frames, and releases the Buffers unused for long.
    ///   Called at the end of each frame.
    /// </summary>
    public void EndFrame(long frame)
    {
        lock (lockObject)
        {
            if (disposed)
                return;

            for (int i = inUse.Count - 1; i >= 0; i--)
            {
                var slot = inUse[i];
                if (slot.Readers > 0 || slot.Waiters > 0 || !slot.Recorded)
                    continue;
                if (!slot.Expired)
                {
                    if (frame - slot.Frame < ExpiryFrames)
                        continue;
                    slot.ExpiredGeneration = slot.Generation;
                    slot.Generation++;
                    slot.Expired = true;
                }
                // A copy into the Buffer must end before the next one starts
                if (slot.IsCompleted(device))
                    Free(slot);
            }

            UnmapBorrowed();

            foreach (var slot in slots)
            {
                if (!slot.InUse && slot.SizeClass >= 0 && slot.Buffer is not null && frame - slot.Frame > TrimFrames)
                {
                    slot.Unmap();
                    slot.Buffer.Dispose();
                    slot.Buffer = null;
                }
            }
        }
    }

    // Under the lock, on a thread that can map
    private void UnmapBorrowed()
    {
        if (toUnmap.Count == 0 || !CanMapHere())
            return;

        foreach (var slot in toUnmap)
        {
            slot.Unmap();
            slot.Buffer = null;
            freeBorrowed.Push(slot);
        }
        toUnmap.Clear();
    }

    /// <summary>
    ///   Releases the Buffers of the pool. The pending read-backs throw from now on.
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
                if (slot.SizeClass >= 0)
                    slot.Buffer?.Dispose();
                slot.Buffer = null;
            }
            inUse.Clear();
            toUnmap.Clear();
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
            if (disposed)
            {
                inFlight = false;
                return true;
            }
            UnmapBorrowed();

            var allMapped = true;
            foreach (var slot in inUse)
            {
                if (slot.Memory is not null || slot.Expired)
                    continue;
                if (slot.IsCompleted(device))
                    slot.Map();
                else
                    allMapped = false;
            }
            Monitor.PulseAll(lockObject);

            inFlight = !allMapped;
            return allMapped;
        }
    }
#endif
}
