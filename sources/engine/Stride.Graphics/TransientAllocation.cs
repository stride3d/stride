// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   Memory that the CPU writes and the GPU reads during one frame, allocated by <see cref="CommandList.AllocateTransient"/>.
/// </summary>
public readonly unsafe struct TransientAllocation
{
    internal TransientAllocation(Buffer buffer, int offset, int size, nint pointer)
    {
        Buffer = buffer;
        Offset = offset;
        Size = size;
        Pointer = pointer;
    }

    /// <summary>
    ///   Gets the Buffer the memory is in, to bind at <see cref="Offset"/>.
    /// </summary>
    /// <remarks>
    ///   The Buffer holds the allocations of other users too: don't dispose it, write it or bind it at another offset.
    /// </remarks>
    public Buffer Buffer { get; }

    /// <summary>
    ///   Gets the offset of the memory in <see cref="Buffer"/>, in bytes.
    /// </summary>
    public int Offset { get; }

    /// <summary>
    ///   Gets the size of the memory, in bytes.
    /// </summary>
    public int Size { get; }

    /// <summary>
    ///   Gets the address of the memory, for the CPU to write.
    /// </summary>
    public nint Pointer { get; }

    /// <summary>
    ///   Gets the memory as a span of <typeparamref name="T"/>, for the CPU to write.
    /// </summary>
    /// <remarks>
    ///   The memory is write-combined: write it in order, and don't read it, as reading it is very slow.
    /// </remarks>
    public Span<T> AsSpan<T>() where T : unmanaged => new((void*) Pointer, Size / sizeof(T));
}
