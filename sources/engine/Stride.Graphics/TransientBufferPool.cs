// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if !STRIDE_GRAPHICS_API_NULL

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Stride.Graphics;

/// <summary>
///   A <see cref="CpuAccess.Write"/> Buffer that <see cref="CommandList.AllocateTransient"/> gives memory from, from its
///   start to its end.
/// </summary>
internal sealed unsafe class TransientBuffer(Buffer buffer) : IPooledBuffer
{
    /// <summary>
    ///   Gets the Buffer.
    /// </summary>
    public Buffer Buffer { get; } = buffer;

    /// <summary>
    ///   The memory the CPU writes, or <see langword="null"/> once the pool destroyed the Buffer. Direct3D 12 and Vulkan map
    ///   the Buffer for its whole life. Direct3D 11 writes a copy in CPU memory, and copies it to the Buffer before a command
    ///   may read it, so that no Buffer stays mapped across other work.
    /// </summary>
    public byte* Memory;

    /// <summary>
    ///   The bytes from the start of the Buffer copied to it already: Direct3D 11 only.
    /// </summary>
    public int UploadedSize;

    /// <summary>
    ///   Gets the bytes already allocated, from the start of the Buffer.
    /// </summary>
    public int AllocatedSize => offset;

    /// <inheritdoc/>
    public int Size => (int) Buffer.SizeInBytes;

    private int offset;

    /// <summary>
    ///   Allocates memory at the end of what the Buffer already gives, if it has room.
    /// </summary>
    /// <param name="size">The size of the memory, in bytes.</param>
    /// <param name="alignment">The alignment of the offset, a power of two.</param>
    /// <param name="allocationOffset">When the method returns <see langword="true"/>, the offset of the memory in the Buffer.</param>
    /// <returns><see langword="true"/> if the Buffer had room; otherwise, <see langword="false"/>.</returns>
    public bool TryAllocate(int size, int alignment, out int allocationOffset)
    {
        allocationOffset = (offset + alignment - 1) & ~(alignment - 1);
        if (allocationOffset + (long) size > Buffer.SizeInBytes)
            return false;

        offset = allocationOffset + size;
        return true;
    }

    /// <summary>
    ///   Makes the whole Buffer available again, once the GPU no longer reads it.
    /// </summary>
    public void Reset()
    {
        offset = 0;
        UploadedSize = 0;
    }

    /// <summary>
    ///   Destroys the Buffer, and on Direct3D 11 its index Buffer and its copy in CPU memory.
    /// </summary>
    public void Destroy()
    {
        Buffer.Dispose();
#if STRIDE_GRAPHICS_API_DIRECT3D11
        Buffer.TransientIndexBuffer?.Dispose();
        NativeMemory.Free(Memory);
#endif
        Memory = null;
    }
}

/// <summary>
///   The Buffers of a Graphics Device that <see cref="CommandList.AllocateTransient"/> gives memory from: the free ones, and
///   the ones the GPU may read until a frame completes.
/// </summary>
/// <remarks>
///   Each Command List fills Buffers of its own, so that an allocation takes no lock until a Buffer is full. The Buffers a
///   Command List filled in a frame are retired at that frame, and are free again once the graphics queue has completed it.
/// </remarks>
internal sealed class TransientBufferPool(GraphicsDevice device) : SizeClassBufferPool<TransientBuffer, ulong>(BufferSize)
{
    /// <summary>
    ///   The size of the smallest Buffer, in bytes. Each thread that records commands holds one for each frame in flight,
    ///   however little it writes: a larger size costs memory on a CPU with many cores.
    /// </summary>
    public const int BufferSize = 1 << 20;

#if STRIDE_GRAPHICS_API_DIRECT3D11
    private ulong currentFrame = 1;

    /// <summary>
    ///   Gets the number of the frame being recorded.
    /// </summary>
    public ulong CurrentFrame => Volatile.Read(ref currentFrame);

    /// <summary>
    ///   Ends the current frame and starts the next one.
    /// </summary>
    public void EndFrame() => Interlocked.Increment(ref currentFrame);

    // Direct3D 11 gives a Buffer new memory when it is mapped with a discard: an ended frame no longer needs the old one
    protected override bool IsCompleted(ulong frame) => frame < CurrentFrame;
#else
    /// <summary>
    ///   Gets the number of the frame being recorded.
    /// </summary>
    public ulong CurrentFrame => device.Frames.CurrentFrame;

    // Only the graphics queue runs Command Lists: a long upload doesn't keep the Buffers from being reused
    protected override bool IsCompleted(ulong frame) => device.Frames.IsCompletedOnGraphicsQueue(frame);
#endif

    protected override unsafe TransientBuffer CreateBuffer(int size)
    {
#if STRIDE_GRAPHICS_API_DIRECT3D11
        // Direct3D 11 can't bind a constant buffer that is also a vertex or an index buffer, and feature levels 9.x can't
        // bind a vertex buffer that is also an index buffer: there, an index buffer of its own gets the same data
        var separateIndexBuffer = device.Features.CurrentProfile < GraphicsProfile.Level_10_0;
        var flags = separateIndexBuffer ? BufferFlags.VertexBuffer : BufferFlags.VertexBuffer | BufferFlags.IndexBuffer;
#else
        const BufferFlags flags = BufferFlags.VertexBuffer | BufferFlags.IndexBuffer | BufferFlags.ConstantBuffer;
#endif
        var buffer = Buffer.New(device, new BufferDescription(size, flags, CpuAccess.Write));
        buffer.Name = "Transient memory";

        var transientBuffer = new TransientBuffer(buffer);
#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (separateIndexBuffer)
        {
            buffer.TransientIndexBuffer = Buffer.New(device, new BufferDescription(size, BufferFlags.IndexBuffer, CpuAccess.Write));
            buffer.TransientIndexBuffer.Name = "Transient memory (indices)";
        }
        transientBuffer.Memory = (byte*) NativeMemory.Alloc((nuint) size);
#else
        fixed (byte* memory = buffer.Map())
            transientBuffer.Memory = memory;
#endif
        return transientBuffer;
    }

    protected override void DestroyBuffer(TransientBuffer buffer) => buffer.Destroy();
}

public partial class CommandList
{
    // The Buffer the Command List allocates from, and all the ones it filled in transientFrame
    private TransientBuffer transientBuffer;
    private readonly List<TransientBuffer> transientBuffers = [];
    private ulong transientFrame;

    /// <summary>
    ///   Allocates memory that the CPU writes and the GPU reads during the current frame, such as the vertices of a batch
    ///   of sprites.
    /// </summary>
    /// <param name="sizeInBytes">The size of the memory, in bytes.</param>
    /// <param name="alignment">
    ///   The alignment of <see cref="TransientAllocation.Offset"/>, a power of two. Constants need
    ///   <see cref="GraphicsDeviceFeatures.ConstantBufferOffsetAlignment"/>.
    /// </param>
    /// <returns>The memory, with the Buffer and the offset to bind it at.</returns>
    /// <remarks>
    ///   <para>
    ///     Write all of the memory before recording the commands that read it, and read it only in commands submitted in
    ///     the same frame: once the GPU has completed the frame, which ends with <see cref="GraphicsDevice.End"/>, the
    ///     memory is given to other allocations.
    ///   </para>
    ///   <para>
    ///     Bind it with <see cref="TransientAllocation.Buffer"/> at <see cref="TransientAllocation.Offset"/>, for example
    ///     <c>SetVertexBuffer(0, allocation.Buffer, allocation.Offset, stride)</c>. The Command List doesn't have to be open:
    ///     the memory is the Command List's, not the recording's. One thread at a time allocates from a Command List.
    ///   </para>
    ///   <para>
    ///     On Direct3D 12 and Vulkan, the Buffer binds as a vertex, index or constant buffer. On Direct3D 11, it binds as a
    ///     vertex or index buffer only, never as a constant buffer, and the memory is copied to it when the Command List next
    ///     binds a vertex or index buffer, draws, dispatches or copies: what the CPU writes after that doesn't reach the GPU.
    ///   </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///   <paramref name="sizeInBytes"/> is negative, or <paramref name="alignment"/> is not a power of two.
    /// </exception>
    public unsafe TransientAllocation AllocateTransient(int sizeInBytes, int alignment = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeInBytes);
        if (alignment <= 0 || !BitOperations.IsPow2(alignment))
            throw new ArgumentOutOfRangeException(nameof(alignment), alignment, "The alignment must be a power of two.");

        var pool = GraphicsDevice.TransientBuffers;
        var frame = pool.CurrentFrame;
        if (frame != transientFrame)
        {
            RetireTransientBuffers();
            transientFrame = frame;
        }

        if (transientBuffer is null || !transientBuffer.TryAllocate(sizeInBytes, alignment, out var offset))
        {
            transientBuffer = pool.Acquire(sizeInBytes);
            transientBuffers.Add(transientBuffer);

            var allocated = transientBuffer.TryAllocate(sizeInBytes, alignment, out offset);
            Debug.Assert(allocated, "A Buffer from the pool is large enough for the allocation.");
        }

#if STRIDE_GRAPHICS_API_DIRECT3D11
        if (!pendingTransientBuffers.Contains(transientBuffer))
            pendingTransientBuffers.Add(transientBuffer);
#endif
        return new TransientAllocation(transientBuffer.Buffer, offset, sizeInBytes, (nint) (transientBuffer.Memory + offset));
    }

    /// <summary>
    ///   Retires the Buffers the Command List filled in its last frame, when the frame changed or the Command List is destroyed.
    /// </summary>
    private void RetireTransientBuffers()
    {
#if STRIDE_GRAPHICS_API_DIRECT3D11
        // Never read by a command: nothing to copy
        pendingTransientBuffers.Clear();
#endif
        transientBuffer = null;
        GraphicsDevice.TransientBuffers.Retire(transientBuffers, transientFrame);
    }
}

public partial class GraphicsDevice
{
    /// <summary>
    ///   The Buffers <see cref="CommandList.AllocateTransient"/> gives memory from.
    /// </summary>
    internal TransientBufferPool TransientBuffers;
}

#endif
