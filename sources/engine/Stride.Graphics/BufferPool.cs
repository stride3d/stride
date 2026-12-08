// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;

namespace Stride.Graphics
{
    internal class BufferPool : IDisposable
    {
#if STRIDE_GRAPHICS_API_DIRECT3D12
        private const bool UseBufferOffsets = true;
#elif STRIDE_GRAPHICS_API_VULKAN
        private const bool UseBufferOffsets = true;
#else
        private const bool UseBufferOffsets = false;
#endif

        private readonly int constantBufferAlignment;
        public int Size;
        public IntPtr Data;

        // The transient memory of the frame, from the Command List: null until the first allocation of the frame
        private Buffer constantBuffer;
        private int constantBufferOffset;
        private CommandList commandList;

        private int bufferAllocationOffset;

        internal BufferPool(GraphicsDevice graphicsDevice, int size)
        {
            constantBufferAlignment = graphicsDevice.ConstantBufferDataPlacementAlignment;
            if (size % constantBufferAlignment != 0)
                throw new ArgumentException($"size needs to be a multiple of constant buffer alignment ({constantBufferAlignment})", nameof(size));

            Size = size;

#pragma warning disable 162 // Unreachable code detected
            if (!UseBufferOffsets)
                Data = Marshal.AllocHGlobal(size);
#pragma warning restore 162

            Reset();
        }

        public static BufferPool New(GraphicsDevice graphicsDevice, int size)
        {
            return new BufferPool(graphicsDevice, size);
        }

        public void Dispose()
        {
#pragma warning disable 162 // Unreachable code detected
            if (UseBufferOffsets)
                constantBuffer = null;
            else
                Marshal.FreeHGlobal(Data);
#pragma warning restore 162
            Data = IntPtr.Zero;
        }

        /// <summary>
        ///   Gets the memory of the pool for the frame, if it has none yet.
        /// </summary>
        /// <param name="commandList">The Command List the memory is allocated from, which can be closed.</param>
        public void Map(CommandList commandList)
        {
            this.commandList = commandList;

#pragma warning disable 162 // Unreachable code detected
            if (UseBufferOffsets && constantBuffer is null)
            {
                // Written and read during the frame: the GPU reads it at an offset of a Buffer it shares
                var memory = commandList.AllocateTransient(Size, constantBufferAlignment);
                constantBuffer = memory.Buffer;
                constantBufferOffset = memory.Offset;
                Data = memory.Pointer;
            }
#pragma warning restore 162
        }

        public void Reset()
        {
#pragma warning disable 162
            if (UseBufferOffsets)
            {
                // The memory of the previous frame stays with it: the next Map takes new memory
                constantBuffer = null;
                Data = IntPtr.Zero;
            }
#pragma warning restore 162

            bufferAllocationOffset = 0;
        }

        public bool CanAllocate(int size)
        {
            return bufferAllocationOffset + size <= Size;
        }

        public void Allocate(GraphicsDevice graphicsDevice, int size, BufferPoolAllocationType type, ref BufferPoolAllocationResult bufferPoolAllocationResult)
        {
            var result = bufferAllocationOffset;
            bufferAllocationOffset += size;

            // Align next allocation
            // Note: total Size should be a multiple of alignment, so that CanAllocate() and Allocate() Size check matches
            bufferAllocationOffset = (bufferAllocationOffset + constantBufferAlignment - 1) / constantBufferAlignment * constantBufferAlignment;

            if (bufferAllocationOffset > Size)
                throw new InvalidOperationException();

            // Map (if needed)
#pragma warning disable 162
            if (UseBufferOffsets && constantBuffer is null)
                Map(commandList);
#pragma warning restore 162

            bufferPoolAllocationResult.Data = Data + result;
            bufferPoolAllocationResult.Size = size;

#pragma warning disable 162
            if (UseBufferOffsets)
            {
                bufferPoolAllocationResult.Uploaded = true;
                bufferPoolAllocationResult.Offset = constantBufferOffset + result;
                bufferPoolAllocationResult.Buffer = constantBuffer;
            }
            else
            {
                bufferPoolAllocationResult.Uploaded = false;

                if (type == BufferPoolAllocationType.UsedMultipleTime)
                {
                    if (bufferPoolAllocationResult.Buffer == null || bufferPoolAllocationResult.Buffer.SizeInBytes != size)
                    {
                        // Release old buffer in case size changed
                        if (bufferPoolAllocationResult.Buffer != null)
                            bufferPoolAllocationResult.Buffer.Dispose();

                        bufferPoolAllocationResult.Buffer = Buffer.Constant.New(graphicsDevice, size, graphicsDevice.Features.HasResourceRenaming ? CpuAccess.Write : CpuAccess.None);
                        //bufferPoolAllocationResult.Buffer = Buffer.New(graphicsDevice, size, BufferFlags.ConstantBuffer);
                    }
                }
            }
#pragma warning restore 162
        }
    }

    public enum BufferPoolAllocationType
    {
        /// <summary>
        /// Notify the allocator that this buffer won't be reused for much more than 1 (or few) draw calls.
        /// In practice, on older D3D11 (not 11.1), we won't use a dedicated cbuffer.
        /// This has no effect on new API where we can bind cbuffer offsets.
        /// </summary>
        UsedOnce,

        /// <summary>
        /// Notify the allocator that this buffer will be reused for many draw calls.
        /// In practice, on older D3D11 (not 11.1), we will use a dedicated cbuffer.
        /// This has no effect on new API where we can bind cbuffer offsets.
        /// </summary>
        UsedMultipleTime
    }
}
