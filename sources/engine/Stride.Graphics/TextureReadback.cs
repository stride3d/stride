// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;

using Stride.Core;

namespace Stride.Graphics;

/// <summary>
///   Reads a subresource of a <see cref="Texture"/> back to the CPU without waiting for the GPU: a copy into a Buffer
///   the CPU reads once the submission that copies it has completed.
/// </summary>
/// <remarks>
///   <para>
///     One object reads back again and again, for example once per frame: each <see cref="Copy"/> goes into a Buffer of its
///     own while the GPU has not run the older copies, up to a few of them, and <see cref="TryGetData"/> reads the newest
///     copy the GPU has run. The Buffers are reused, and grow when a subresource needs more room.
///   </para>
///   <para>
///     <see cref="Copy"/> and <see cref="Dispose"/> run on the thread that records the copies: the render thread on
///     Direct3D 11. <see cref="IsReady"/>, <see cref="Footprint"/> and <see cref="TryGetData"/> run on any thread, also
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
///   if (readback.TryGetData&lt;Color&gt;(pixels))   // a copy of an earlier frame
///       Use(pixels);
///   readback.Copy(commandList, texture);
///   </code>
/// </example>
public sealed class TextureReadback : IDisposable
{
    private readonly ReadbackRing<TextureFootprint> ring;

    /// <summary>
    ///   Creates an object that reads back Textures of a Graphics Device.
    /// </summary>
    /// <param name="device">The Graphics Device of the Textures to read back.</param>
    /// <param name="capacity">
    ///   The number of copies the object keeps at most. Past it, a <see cref="Copy"/> drops the oldest copy the GPU has
    ///   not run yet.
    /// </param>
    public TextureReadback(GraphicsDevice device, int capacity = 4)
    {
        ring = new ReadbackRing<TextureFootprint>(device, capacity, nameof(TextureReadback));
    }

    /// <summary>
    ///   Gets where the texels of the newest copy the GPU has run are in its Buffer, with their size and format: the
    ///   copy the next <see cref="TryGetData"/> reads. Before the GPU has run a copy, the footprint of the last
    ///   <see cref="Copy"/>.
    /// </summary>
    public TextureFootprint Footprint
    {
        get
        {
            ring.Pin(out var footprint);
            return footprint;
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
    ///   Records a copy of a subresource of a Texture, or of a box of texels of one, to read once the Command List has been
    ///   submitted and the GPU has run it.
    /// </summary>
    /// <param name="commandList">The Command List that records the copy.</param>
    /// <param name="texture">The Texture to read back.</param>
    /// <param name="subresource">
    ///   The index of the subresource of the whole Texture (the parent of a View): <c>arraySlice * MipLevelCount + mipLevel</c>.
    /// </param>
    /// <param name="region">The box of texels of the subresource to read back, or <see langword="null"/> for all of it.</param>
    /// <param name="plane">
    ///   The plane of a depth-stencil Texture with a stencil (see <see cref="TexturePlane"/>); <see langword="null"/> for any
    ///   other format.
    /// </param>
    public void Copy(CommandList commandList, Texture texture, int subresource = 0, ResourceRegion? region = null, TexturePlane? plane = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(texture);

        var footprint = region is ResourceRegion box
            ? texture.GetCopyableFootprint(subresource, box, plane: plane)
            : texture.GetCopyableFootprint(subresource, plane: plane);
        var slot = ring.Acquire(footprint.Size);
        TextureFootprint copied;
        try
        {
            copied = commandList.CopyTextureToBuffer(texture, subresource, slot.Buffer, bufferOffset: 0, region, plane);
        }
        catch
        {
            ring.Abandon(slot);
            throw;
        }
        ring.Recorded(slot, copied);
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
        ring.WaitForLast(commandList, "TextureReadback.Wait");
    }

    /// <summary>
    ///   Copies the texels of the newest copy the GPU has run into CPU memory, row after row without padding.
    /// </summary>
    /// <remarks>
    ///   After <see cref="IsReady"/> or <see cref="Footprint"/>, it reads the copy they found, even when the GPU has run a
    ///   newer one since: the size of that copy is the one <see cref="Footprint"/> gave.
    /// </remarks>
    /// <typeparam name="T">The type of the texel data.</typeparam>
    /// <param name="destination">Receives <see cref="TextureFootprint.TightSize"/> bytes of the footprint of the copy.</param>
    /// <returns>
    ///   <see langword="true"/> if the data was copied; <see langword="false"/>, without waiting, if the GPU has run no
    ///   copy yet (see <see cref="IsReady"/>).
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is smaller than <see cref="TextureFootprint.TightSize"/>.</exception>
    public bool TryGetData<T>(Span<T> destination) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(destination);
        if (!ring.TryBeginRead(out var slot, out var lastFootprint))
        {
            CheckDestination(lastFootprint, bytes);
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

    private static void CheckDestination(TextureFootprint footprint, Span<byte> destination)
    {
        if (destination.Length < footprint.TightSize)
            throw new ArgumentException($"The destination holds {destination.Length} bytes; the subresource has {footprint.TightSize}.", nameof(destination));
    }

    private static unsafe void CopyOut(ReadbackRing<TextureFootprint>.Slot slot, Span<byte> destination)
        => ReadbackSlot.CopyRows(slot.Memory, slot.Layout, destination[..(int) slot.Layout.TightSize], isFlipped: false);

    /// <inheritdoc/>
    public void Dispose() => ring.Dispose();
}
