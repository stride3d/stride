// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_GRAPHICS_API_VULKAN
using System;
using System.Collections.Generic;
using Stride.Core;
using Vortice.Vulkan;

namespace Stride.Graphics
{
    public partial class Buffer
    {
        internal VkBuffer NativeBuffer;
        internal VkBufferView NativeBufferView;
        internal VkAccessFlags NativeAccessMask;

        /// <summary>
        /// The number of frames a retired native allocation the GPU is done with may wait to be reused before it is destroyed.
        /// </summary>
        private const int MaxFreeAllocationAgeInFrames = 2 * GraphicsDevice.MaxFramesInFlight;

        private struct RetiredAllocation
        {
            public ulong Frame;
            public VkBuffer Buffer;
            public VkDeviceMemory Memory;
            public VkBufferView View;
        }

        // Allocations replaced by a discard, oldest first, each with the frame fence value after which the GPU is done with it
        private readonly Queue<RetiredAllocation> retiredAllocations = new();

        /// <summary>
        /// The number of native buffers and memory allocations this buffer created.
        /// </summary>
        internal int NativeAllocationCount;

        /// <summary>
        /// The size of the <see cref="NativeBuffer"/>: <see cref="SizeInBytes"/> rounded up to a multiple of 4, which <c>vkCmdFillBuffer</c> requires.
        /// </summary>
        internal ulong NativeSizeInBytes => ((ulong) SizeInBytes + 3) & ~3UL;

        /// <summary>
        /// Initializes a new instance of the <see cref="Buffer" /> class.
        /// </summary>
        /// <param name="description">The description.</param>
        /// <param name="viewFlags">Type of the buffer.</param>
        /// <param name="viewFormat">The view format.</param>
        /// <param name="dataPointer">The data pointer.</param>
        protected partial Buffer InitializeFromImpl(ref readonly BufferDescription description, BufferFlags viewFlags, PixelFormat viewFormat, IntPtr dataPointer)
        {
            CheckRawBufferSize(description.SizeInBytes, viewFlags);

            bufferDescription = description;
            //nativeDescription = ConvertToNativeDescription(Description);
            ViewFlags = viewFlags;
            InitCountAndViewFormat(out elementCount, ref viewFormat);
            ViewFormat = viewFormat;
            Recreate(dataPointer);

            if (GraphicsDevice != null)
            {
                GraphicsDevice.RegisterBufferMemoryUsage(SizeInBytes);
            }

            return this;
        }

        /// <inheritdoc/>
        protected internal override unsafe void OnDestroyed(bool immediately = false)
        {
            lock (retiredAllocations)
            {
                GraphicsDevice.RegisterBufferMemoryUsage(-SizeInBytes * retiredAllocations.Count);
                GraphicsDevice.RemoveBufferWithRetiredAllocations(this);

                while (retiredAllocations.Count > 0)
                {
                    var retired = retiredAllocations.Dequeue();
                    CollectNativeObjects(retired.View, retired.Buffer, retired.Memory);
                }
            }

            GraphicsDevice.RegisterBufferMemoryUsage(-SizeInBytes);

            ReleaseNativeObjects();
            OrphanPendingUpload();

            // Unmapped when the memory is freed
            mappedMemory = null;

            base.OnDestroyed(immediately);
        }

        private unsafe partial byte* MapImpl()
        {
            // Host-coherent memory: no flush or invalidate
            void* memory;
            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkMapMemory(NativeMemory, 0, Vortice.Vulkan.Vulkan.VK_WHOLE_SIZE, VkMemoryMapFlags.None, &memory));
            return (byte*) memory;
        }

        private partial void UnmapImpl()
        {
            GraphicsDevice.NativeDeviceApi.vkUnmapMemory(NativeMemory);
        }

        /// <summary>
        /// Hands the native objects to the device to destroy once the GPU is done with them.
        /// </summary>
        private void ReleaseNativeObjects()
        {
            CollectNativeObjects(NativeBufferView, NativeBuffer, NativeMemory);

            NativeBufferView = VkBufferView.Null;
            NativeBuffer = VkBuffer.Null;
            NativeMemory = VkDeviceMemory.Null;
        }

        private void CollectNativeObjects(VkBufferView view, VkBuffer buffer, VkDeviceMemory memory)
        {
            if (view != VkBufferView.Null)
                GraphicsDevice.Collect(view);

            if (buffer != VkBuffer.Null)
                GraphicsDevice.Collect(buffer);

            if (memory != VkDeviceMemory.Null)
                GraphicsDevice.Collect(memory);
        }

        /// <summary>
        /// Gives the buffer new native memory with undefined contents, so that commands already recorded or in flight keep reading the old memory.
        /// </summary>
        /// <remarks>
        /// The old memory is reused by a later rename once the GPU is done with it.
        /// </remarks>
        internal void Rename()
        {
            var needsNewAllocation = true;

            lock (retiredAllocations)
            {
                // Same frame as GraphicsDevice.Collect: the GPU is done with the old memory when the current frame completes
                var current = new RetiredAllocation
                {
                    Frame = GraphicsDevice.Frames.CurrentFrame,
                    Buffer = NativeBuffer,
                    Memory = NativeMemory,
                    View = NativeBufferView,
                };

                if (retiredAllocations.Count > 0 && GraphicsDevice.Frames.IsCompleted(retiredAllocations.Peek().Frame))
                {
                    var free = retiredAllocations.Dequeue();
                    NativeBuffer = free.Buffer;
                    NativeMemory = free.Memory;
                    NativeBufferView = free.View;
                    WriteSyncPoint = default;
                    OrphanPendingUpload();
                    needsNewAllocation = false;
                }
                else
                {
                    NativeBuffer = VkBuffer.Null;
                    NativeMemory = VkDeviceMemory.Null;
                    NativeBufferView = VkBufferView.Null;
                    GraphicsDevice.RegisterBufferMemoryUsage(SizeInBytes);
                }

                retiredAllocations.Enqueue(current);

                if (retiredAllocations.Count == 1)
                    GraphicsDevice.AddBufferWithRetiredAllocations(this);

                if (!needsNewAllocation)
                    TrimFreeAllocationsLocked();
            }

            if (needsNewAllocation)
                Recreate(IntPtr.Zero, clearContents: false);
        }

        /// <summary>
        /// The number of retired native allocations the buffer keeps for reuse.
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
        /// Destroys the retired native allocations that stayed free for long: they are surplus, left by a burst of discards.
        /// </summary>
        /// <remarks>
        /// The oldest retired allocations are reused first.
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
                var oldest = retiredAllocations.Peek();
                if (oldest.Frame + MaxFreeAllocationAgeInFrames >= GraphicsDevice.Frames.LastCompletedFrame)
                    break;

                retiredAllocations.Dequeue();
                CollectNativeObjects(oldest.View, oldest.Buffer, oldest.Memory);
                GraphicsDevice.RegisterBufferMemoryUsage(-SizeInBytes);
                trimmed = true;
            }

            if (trimmed && retiredAllocations.Count == 0)
                GraphicsDevice.RemoveBufferWithRetiredAllocations(this);
        }

        /// <summary>
        /// Replaces the native buffer with a new one initialized with the provided data, keeping the description.
        /// </summary>
        /// <param name="dataPointer">The data to initialize the buffer with, or <see cref="IntPtr.Zero"/> for none.</param>
        public void Recreate(IntPtr dataPointer)
        {
            ThrowIfMapped();
            Recreate(dataPointer, clearContents: true);
        }

        private unsafe void Recreate(IntPtr dataPointer, bool clearContents)
        {
            // A new native buffer: the upload of the previous one doesn't apply
            OrphanPendingUpload();

            var createInfo = new VkBufferCreateInfo
            {
                sType = VkStructureType.BufferCreateInfo,
                size = NativeSizeInBytes,
                flags = VkBufferCreateFlags.None
            };

            createInfo.usage |= VkBufferUsageFlags.TransferSrc;

            // We always fill using transfer
            createInfo.usage |= VkBufferUsageFlags.TransferDst;

            if (CpuAccess == CpuAccess.Read)
            {
                NativeAccessMask = VkAccessFlags.HostRead | VkAccessFlags.HostWrite;
                NativePipelineStageMask |= VkPipelineStageFlags.Host;
            }
            else
            {
                if ((ViewFlags & BufferFlags.VertexBuffer) != 0)
                {
                    createInfo.usage |= VkBufferUsageFlags.VertexBuffer;
                    NativeAccessMask |= VkAccessFlags.VertexAttributeRead;
                    NativePipelineStageMask |= VkPipelineStageFlags.VertexInput;
                }

                if ((ViewFlags & BufferFlags.IndexBuffer) != 0)
                {
                    createInfo.usage |= VkBufferUsageFlags.IndexBuffer;
                    NativeAccessMask |= VkAccessFlags.IndexRead;
                    NativePipelineStageMask |= VkPipelineStageFlags.VertexInput;
                }

                if ((ViewFlags & BufferFlags.ConstantBuffer) != 0)
                {
                    createInfo.usage |= VkBufferUsageFlags.UniformBuffer;
                    NativeAccessMask |= VkAccessFlags.UniformRead;
                    NativePipelineStageMask |= GraphicsDevice.ShaderStages;
                }

                // The usage follows the descriptor type the shader declares for the buffer (see VulkanConvertExtensions):
                // structured and raw buffers bind as storage buffers, typed buffers as texel buffers.
                if (IsStorageBuffer)
                {
                    createInfo.usage |= VkBufferUsageFlags.StorageBuffer;
                }
                else
                {
                    if ((ViewFlags & BufferFlags.ShaderResource) != 0)
                        createInfo.usage |= VkBufferUsageFlags.UniformTexelBuffer;
                    if ((ViewFlags & BufferFlags.UnorderedAccess) != 0)
                        createInfo.usage |= VkBufferUsageFlags.StorageTexelBuffer;
                }

                if (IsStorageBuffer || (ViewFlags & (BufferFlags.ShaderResource | BufferFlags.UnorderedAccess)) != 0)
                {
                    NativeAccessMask |= VkAccessFlags.ShaderRead;
                    NativePipelineStageMask |= GraphicsDevice.ShaderStages;

                    if ((ViewFlags & BufferFlags.UnorderedAccess) != 0)
                        NativeAccessMask |= VkAccessFlags.ShaderWrite;
                }

                if ((ViewFlags & BufferFlags.ArgumentBuffer) != 0)
                {
                    createInfo.usage |= VkBufferUsageFlags.IndirectBuffer;
                    NativeAccessMask |= VkAccessFlags.IndirectCommandRead;
                    NativePipelineStageMask |= VkPipelineStageFlags.DrawIndirect;
                }
            }

            NativeAllocationCount++;

            // Create buffer
            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateBuffer(&createInfo, null, out NativeBuffer));
            SetDebugName();

            // Host-visible memory is always coherent, so that a mapping needs no flush or invalidate; a read-back
            // Buffer prefers memory the CPU caches
            var memoryProperties = VkMemoryPropertyFlags.DeviceLocal;
            var preferredProperties = VkMemoryPropertyFlags.None;
            if (CpuAccess is CpuAccess.Write or CpuAccess.Read)
            {
                memoryProperties = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
                IsHostVisibleHeap = true;
            }
            if (CpuAccess == CpuAccess.Read)
                preferredProperties = VkMemoryPropertyFlags.HostCached;

            GraphicsDevice.NativeDeviceApi.vkGetBufferMemoryRequirements(NativeBuffer, out var memoryRequirements);

            AllocateMemory(memoryProperties, memoryRequirements, preferredProperties);

            if (NativeMemory != VkDeviceMemory.Null)
            {
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkBindBufferMemory(NativeBuffer, NativeMemory, 0));
            }

            // Without data or a clear, the contents stay undefined and nothing is submitted
            if (SizeInBytes > 0 && (dataPointer != IntPtr.Zero || clearContents) && IsHostVisibleHeap)
            {
                // Host-visible memory is written by the host, so that no submission writes it after Buffer.Map: the
                // submissions that read it see what the host wrote before them
                void* hostMemory;
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkMapMemory(NativeMemory, 0, (ulong) SizeInBytes, VkMemoryMapFlags.None, &hostMemory));
                if (dataPointer != IntPtr.Zero)
                    MemoryUtilities.CopyWithAlignmentFallback(hostMemory, (void*) dataPointer, (uint) SizeInBytes);
                else
                    new Span<byte>(hostMemory, SizeInBytes).Clear();
                GraphicsDevice.NativeDeviceApi.vkUnmapMemory(NativeMemory);
                WriteSyncPoint = default;
            }
            else if (SizeInBytes > 0 && (dataPointer != IntPtr.Zero || clearContents))
            {
                var uploader = GraphicsDevice.Uploader;
                var lane = uploader.LaneFor(SizeInBytes);
                UploadBuffer uploadBuffer = null;
                var uploadOffset = 0;
                if (dataPointer != IntPtr.Zero)
                {
                    var uploadMemory = lane.AllocateUploadMemory(SizeInBytes, alignment: 0, out uploadBuffer, out uploadOffset);
                    MemoryUtilities.CopyWithAlignmentFallback((void*) uploadMemory, (void*) dataPointer, (uint) SizeInBytes);
                }

                lock (uploader.Lock)
                {
                    var commandBuffer = lane.Record();

                    if (uploadBuffer is not null)
                    {
                        var uploadResource = uploadBuffer.Buffer;

                        // Barrier
                        PipelineBarriers.Record(GraphicsDevice.NativeDeviceApi, commandBuffer, bufferBarriers: [
                            PipelineBarriers.BufferBarrier(uploadResource, VkPipelineStageFlags.Host, VkAccessFlags.HostWrite, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferRead, (ulong) uploadOffset, (ulong) SizeInBytes)]);

                        // Copy
                        var bufferCopy = new VkBufferCopy
                        {
                            srcOffset = (uint) uploadOffset,
                            dstOffset = 0,
                            size = (uint) SizeInBytes
                        };
                        GraphicsDevice.NativeDeviceApi.vkCmdCopyBuffer(commandBuffer, uploadResource, NativeBuffer, 1, &bufferCopy);
                    }
                    else
                    {
                        GraphicsDevice.NativeDeviceApi.vkCmdFillBuffer(commandBuffer, NativeBuffer, 0, NativeSizeInBytes, 0);
                    }

                    lane.AddBuffer(this, NativeBuffer, NativeAccessMask, SizeInBytes, uploadBuffer);
                }
            }
            else
            {
                WriteSyncPoint = default;
            }

            if (SizeInBytes > 0)
                InitializeViews();
        }

        /// <summary>
        /// Initializes the views.
        /// </summary>
        private void InitializeViews()
        {
            // Only typed buffers (Buffer<T>/RWBuffer<T>) need a VkBufferView: they bind as
            // VK_DESCRIPTOR_TYPE_*_TEXEL_BUFFER, which requires a real VkFormat. Storage buffers are bound directly.
            if (!IsStorageBuffer
                && (ViewFlags & (BufferFlags.ShaderResource | BufferFlags.UnorderedAccess)) != 0
                && ViewFormat != PixelFormat.None)
            {
                NativeBufferView = GetShaderResourceView(ViewFormat);
            }
        }

        /// <summary>
        /// Gets a value indicating whether the buffer binds as a <c>VK_DESCRIPTOR_TYPE_STORAGE_BUFFER</c>:
        /// structured buffers and raw buffers (<c>ByteAddressBuffer</c>), which have no texel format.
        /// </summary>
        private bool IsStorageBuffer => (ViewFlags & (BufferFlags.StructuredBuffer | BufferFlags.RawBuffer)) != 0;

        internal unsafe VkBufferView GetShaderResourceView(PixelFormat viewFormat)
        {
            var createInfo = new VkBufferViewCreateInfo
            {
                sType = VkStructureType.BufferViewCreateInfo,
                buffer = NativeBuffer,
                format = viewFormat == PixelFormat.None ? VkFormat.Undefined : VulkanConvertExtensions.ConvertPixelFormat(viewFormat),
                range = (ulong) SizeInBytes, // this.ElementCount
                //view = (Description.BufferFlags & BufferFlags.RawBuffer) != 0 ? VkBufferViewType.Raw : VkBufferViewType.Formatted,
            };

            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateBufferView(&createInfo, allocator: null, out var bufferView));
            return bufferView;
        }
    }
}
#endif
