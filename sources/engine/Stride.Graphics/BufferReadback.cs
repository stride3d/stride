// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;

using Stride.Core;

namespace Stride.Graphics;

/// <summary>
///   Reads a range of a <see cref="Buffer"/> back to the CPU without waiting for the GPU: a copy into a Buffer the CPU
///   reads once the submission that copies it has completed.
/// </summary>
/// <remarks>
///   <para>
///     One object reads back again and again, for example once per frame: each <see cref="Copy"/> goes into a Buffer of its
///     own while the GPU has not run the older copies, up to a few of them, and <see cref="TryGetData"/> reads the newest
///     copy the GPU has run. The Buffers are reused, and grow when a range needs more room.
///   </para>
///   <para>
///     <see cref="Copy"/> and <see cref="Dispose"/> run on the thread that records the copies: the render thread on
///     Direct3D 11. <see cref="IsReady"/>, <see cref="Size"/> and <see cref="TryGetData"/> run on any thread, also
///     while that thread copies, so a worker thread can read the data; and <see cref="Wait"/> too, once the copy is
///     submitted.
///   </para>
///   <para>
///     On Direct3D 11 only the render thread maps a Buffer: it maps the newest copy the GPU has run at the start of each
///     frame and at <see cref="CommandList.Flush"/>, and the other threads see a copy from then on. On the render thread,
///     <see cref="TryGetData"/> maps a copy itself as soon as the GPU has run it.
///   </para>
/// </remarks>
/// <example>
///   <code>
///   // Each frame
///   if (readback.TryGetData&lt;uint&gt;(values))   // a copy of an earlier frame
///       Use(values);
///   readback.Copy(commandList, counters);
///   </code>
/// </example>
public sealed class BufferReadback : IDisposable
{
    private readonly ReadbackRing<long> ring;

    /// <summary>
    ///   Creates an object that reads back Buffers of a Graphics Device.
    /// </summary>
    /// <param name="device">The Graphics Device of the Buffers to read back.</param>
    /// <param name="capacity">
    ///   The number of copies the object keeps at most. Past it, a <see cref="Copy"/> drops the oldest copy the GPU has
    ///   not run yet.
    /// </param>
    public BufferReadback(GraphicsDevice device, int capacity = 4)
    {
        ring = new ReadbackRing<long>(device, capacity, nameof(BufferReadback));
    }

    /// <summary>
    ///   Gets the number of bytes of the newest copy the GPU has run: the copy the next <see cref="TryGetData"/> reads.
    ///   Before the GPU has run a copy, the size of the last <see cref="Copy"/>.
    /// </summary>
    public long Size
    {
        get
        {
            ring.Pin(out var size);
            return size;
        }
    }

    /// <summary>
    ///   Gets a value indicating whether the CPU can read a copy without waiting: the Command List that records it has
    ///   been submitted and the GPU has run it.
    /// </summary>
    /// <remarks>
    ///   It never waits. On Direct3D 11 a copy reaches the GPU at <see cref="CommandList.Flush"/> or at the end of the
    ///   frame, as a submission does on the other APIs; on another thread than the render thread, a copy is ready once the
    ///   render thread has mapped it.
    /// </remarks>
    public bool IsReady => ring.Pin(out _);

    /// <summary>
    ///   Records a copy of a range of a Buffer, to read once the Command List has been submitted and the GPU has run it.
    /// </summary>
    /// <param name="commandList">The Command List that records the copy.</param>
    /// <param name="source">The Buffer to read back. Not a <see cref="CpuAccess.Read"/> one: map that one instead.</param>
    /// <param name="offset">The offset of the first byte to read back.</param>
    /// <param name="size">The number of bytes to read back, or <see langword="null"/> for the rest of the Buffer.</param>
    /// <exception cref="ArgumentException">
    ///   <paramref name="source"/> is <see cref="CpuAccess.Read"/>, or the range is outside it.
    /// </exception>
    public void Copy(CommandList commandList, Buffer source, long offset = 0, long? size = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(source);

        var length = size ?? source.SizeInBytes - offset;
        if (offset < 0 || length < 0 || offset + length > source.SizeInBytes)
            throw new ArgumentException($"Bytes {offset} to {offset + length} are not all in the Buffer ({source.SizeInBytes} bytes).", nameof(offset));

        var slot = ring.Acquire(length);
        try
        {
            commandList.CopyBuffer(source, offset, slot.Buffer, destinationOffset: 0, length);
        }
        catch
        {
            ring.Abandon(slot);
            throw;
        }
        ring.Recorded(slot, length);
    }

    /// <summary>
    ///   Blocks until the GPU has run the last <see cref="Copy"/>, so that the CPU can read it. To go on without waiting,
    ///   check <see cref="IsReady"/> in a later frame.
    /// </summary>
    /// <remarks>
    ///   A copy <paramref name="commandList"/> still records is submitted first: call it then on the thread that records
    ///   it. On Direct3D 11, on another thread than the render thread, it returns once the render thread has mapped the
    ///   copy, at the start of a frame or at <see cref="CommandList.Flush"/>: don't call it on a thread the render thread
    ///   waits for.
    /// </remarks>
    /// <param name="commandList">The Command List that records the last copy.</param>
    /// <exception cref="InvalidOperationException">
    ///   Nothing was copied, or the Command List that records the last copy was closed without being submitted.
    /// </exception>
    public void Wait(CommandList commandList)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ring.WaitForLast(commandList, "BufferReadback.Wait");
    }

    /// <summary>
    ///   Copies the bytes of the newest copy the GPU has run into CPU memory.
    /// </summary>
    /// <remarks>
    ///   After <see cref="IsReady"/> or <see cref="Size"/>, it reads the copy they found, even when the GPU has run a
    ///   newer one since: the size of that copy is the one <see cref="Size"/> gave.
    /// </remarks>
    /// <typeparam name="T">The type of the data.</typeparam>
    /// <param name="destination">Receives the <see cref="Size"/> bytes of the copy.</param>
    /// <returns>
    ///   <see langword="true"/> if the data was copied; <see langword="false"/>, without waiting, if the GPU has run no
    ///   copy yet (see <see cref="IsReady"/>).
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is smaller than <see cref="Size"/>.</exception>
    public bool TryGetData<T>(Span<T> destination) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(destination);
        if (!ring.TryBeginRead(out var slot, out var lastSize))
        {
            CheckDestination(lastSize, bytes);
            return false;
        }

        try
        {
            CheckDestination(slot.Layout, bytes);
            CopyOut(slot, bytes);
        }
        finally
        {
            ring.EndRead(slot);
        }
        return true;
    }

    private static void CheckDestination(long size, Span<byte> destination)
    {
        if (destination.Length < size)
            throw new ArgumentException($"The destination holds {destination.Length} bytes; the copy has {size}.", nameof(destination));
    }

    private static unsafe void CopyOut(ReadbackRing<long>.Slot slot, Span<byte> destination)
    {
        new ReadOnlySpan<byte>(slot.Memory, (int) slot.Layout).CopyTo(destination);
    }

    /// <inheritdoc/>
    public void Dispose() => ring.Dispose();
}
