// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;

namespace Stride.Graphics;

/// <summary>
///   The data of a <see cref="Buffer"/> or a <see cref="Texture"/> on its way back to the CPU: a copy the GPU runs once
///   its Command List is submitted, which the CPU reads once.
/// </summary>
/// <remarks>
///   <para>
///     <see cref="Buffer.ReadBack{T}(CommandList)"/> and <see cref="Texture.ReadBack{T}"/> record the copy and never wait.
///     <see cref="IsCompleted"/> and <see cref="TryGetData"/> never wait either: check them in a later frame. Only
///     <see cref="Wait()"/> blocks.
///   </para>
///   <para>
///     The data is read once: the first <see cref="Wait()"/> or <see cref="TryGetData"/> that gets it gives the memory of
///     the copy back to the pool of the <see cref="GraphicsDevice"/>, and any later read throws. A read-back nobody reads
///     goes back to the pool 8 frames after its copy, and reading it then throws.
///   </para>
///   <para>
///     <see cref="IsCompleted"/>, <see cref="TryGetData"/> and <see cref="Wait()"/> work on any thread. On Direct3D 11
///     only the render thread maps the copies: on another thread, a copy can be read once the render thread mapped it, at
///     the start of a frame or at <see cref="CommandList.Flush"/>.
///   </para>
///   <para>
///     To read the same data each frame, a <see cref="BufferReadback"/> or a <see cref="TextureReadback"/> keeps its
///     Buffers.
///   </para>
/// </remarks>
/// <example>
///   <code>
///   // In a frame
///   pending = buffer.ReadBack&lt;uint&gt;(commandList);
///
///   // In a later frame
///   if (pending.TryGetData(counters))
///       Use(counters);
///   </code>
/// </example>
/// <typeparam name="T">The type of the elements of the data.</typeparam>
public readonly struct PendingReadback<T> where T : unmanaged
{
    private readonly ReadbackPool pool;
    private readonly int index;
    private readonly int generation;

    internal PendingReadback(ReadbackPool pool, int index, int generation, int length)
    {
        this.pool = pool;
        this.index = index;
        this.generation = generation;
        Length = length;
    }

    /// <summary>
    ///   Gets the number of elements of the data: the length a destination of <see cref="TryGetData"/> or
    ///   <see cref="Wait(Span{T})"/> needs at least.
    /// </summary>
    public int Length { get; }

    /// <summary>
    ///   Gets a value indicating whether the data can be read without waiting: the Command List that records the copy
    ///   was submitted, and the GPU has run it. It never waits.
    /// </summary>
    /// <exception cref="InvalidOperationException">The data was read already, or expired.</exception>
    public bool IsCompleted => Pool.IsCompleted(index, generation);

    /// <summary>
    ///   Copies the data into CPU memory if the GPU has run the copy. It never waits.
    /// </summary>
    /// <param name="destination">Receives the data; it holds at least <see cref="Length"/> elements.</param>
    /// <returns>
    ///   <see langword="true"/> if the data was copied, which reads it; <see langword="false"/> if the copy is not
    ///   completed yet (see <see cref="IsCompleted"/>).
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> holds fewer than <see cref="Length"/> elements.</exception>
    /// <exception cref="InvalidOperationException">The data was read already, or expired.</exception>
    public bool TryGetData(Span<T> destination) => Pool.TryRead(index, generation, MemoryMarshal.AsBytes(destination));

    /// <summary>
    ///   Blocks until the GPU has run the copy, then returns the data. To go on without waiting, check
    ///   <see cref="IsCompleted"/> or call <see cref="TryGetData"/> in a later frame.
    /// </summary>
    /// <remarks>
    ///   A copy the Command List still records is submitted first (see <see cref="Wait(Span{T})"/>).
    /// </remarks>
    /// <returns>A new array of <see cref="Length"/> elements.</returns>
    /// <exception cref="InvalidOperationException">The data was read already, or expired.</exception>
    public T[] Wait()
    {
        var data = new T[Length];
        Wait(data);
        return data;
    }

    /// <summary>
    ///   Blocks until the GPU has run the copy, then copies the data into CPU memory. To go on without waiting, check
    ///   <see cref="IsCompleted"/> or call <see cref="TryGetData"/> in a later frame.
    /// </summary>
    /// <remarks>
    ///   When the Command List that records the copy is not submitted yet, <see cref="Wait(Span{T})"/> submits it
    ///   (see <see cref="CommandList.Flush"/>): call it then on the thread that records that Command List. On Direct3D
    ///   11, on another thread than the render thread, it returns once the render thread has mapped the copy, at the start
    ///   of a frame or at <see cref="CommandList.Flush"/>: don't call it on a thread the render thread waits for.
    /// </remarks>
    /// <param name="destination">Receives the data; it holds at least <see cref="Length"/> elements.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> holds fewer than <see cref="Length"/> elements.</exception>
    /// <exception cref="InvalidOperationException">
    ///   The data was read already, or expired; or the Command List that records the copy was closed without being submitted.
    /// </exception>
    public void Wait(Span<T> destination) => Pool.Wait(index, generation, MemoryMarshal.AsBytes(destination));

    private ReadbackPool Pool => pool ?? throw new InvalidOperationException($"This {nameof(PendingReadback<T>)} reads nothing: get one from Buffer.ReadBack or Texture.ReadBack.");
}

/// <summary>
///   The contents of a whole <see cref="Texture"/> on their way back to the CPU, as an <see cref="Image"/>: copies the GPU
///   runs once their Command List is submitted, which the CPU reads once.
/// </summary>
/// <remarks>
///   <see cref="Texture.ReadBackImage"/> records the copies and never waits, nor does <see cref="IsCompleted"/>: check it
///   in a later frame. Only <see cref="Wait"/> blocks. It reads once and expires as a <see cref="PendingReadback{T}"/> does.
/// </remarks>
public readonly struct PendingImageReadback
{
    private readonly ReadbackPool pool;
    private readonly int index;
    private readonly int generation;

    internal PendingImageReadback(ReadbackPool pool, int index, int generation)
    {
        this.pool = pool;
        this.index = index;
        this.generation = generation;
    }

    /// <summary>
    ///   Gets a value indicating whether the Image can be read without waiting: the Command List that records the copies
    ///   was submitted, and the GPU has run them. It never waits.
    /// </summary>
    /// <exception cref="InvalidOperationException">The Image was read already, or expired.</exception>
    public bool IsCompleted => Pool.IsCompleted(index, generation);

    /// <summary>
    ///   Blocks until the GPU has run the copies, then returns the contents of the Texture in a new <see cref="Image"/>.
    ///   To go on without waiting, check <see cref="IsCompleted"/> in a later frame.
    /// </summary>
    /// <remarks>
    ///   It submits the Command List and waits on the same terms as <see cref="PendingReadback{T}.Wait(Span{T})"/>.
    ///   The caller disposes the Image.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The Image was read already, or expired.</exception>
    public Image Wait() => Pool.WaitImage(index, generation);

    private ReadbackPool Pool => pool ?? throw new InvalidOperationException($"This {nameof(PendingImageReadback)} reads nothing: get one from Texture.ReadBackImage.");
}
