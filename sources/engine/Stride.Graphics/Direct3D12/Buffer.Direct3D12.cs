// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;

using D3D12Range = Silk.NET.Direct3D12.Range;

using Stride.Core;
using Stride.Core.Mathematics;

using static System.Runtime.CompilerServices.Unsafe;

namespace Stride.Graphics
{
    public unsafe partial class Buffer
    {
        // Internal Direct3D 12 Resource description
        private ResourceDesc nativeDescription;

        internal ulong GPUVirtualAddress;

        /// <summary>
        ///   The native resource of one allocation of the Buffer, with its address and views.
        /// </summary>
        private record struct NativeAllocation(ComPtr<ID3D12Resource> Resource, ulong GPUVirtualAddress, CpuDescriptorHandle ShaderResourceView, CpuDescriptorHandle UnorderedAccessView);

        private NativeAllocation CurrentAllocation
        {
            get => new(NativeResource, GPUVirtualAddress, NativeShaderResourceView, NativeUnorderedAccessView);
            set
            {
                // The reference moves with the allocation
                if (value.Resource.IsNotNull())
                    SetNativeDeviceChild(value.Resource.AsDeviceChild());
                else
                    UnsetNativeDeviceChild();

                (_, GPUVirtualAddress, NativeShaderResourceView, NativeUnorderedAccessView) = value;
            }
        }

        /// <summary>
        ///   Initializes this <see cref="Buffer"/> instance with the provided options.
        /// </summary>
        /// <param name="description">A <see cref="BufferDescription"/> structure describing the buffer characteristics.</param>
        /// <param name="viewFlags">A combination of flags determining how the Views over this buffer should behave.</param>
        /// <param name="viewFormat">
        ///   View format used if the buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="dataPointer">The data pointer to the data to initialize the buffer with.</param>
        /// <returns>This same instance of <see cref="Buffer"/> already initialized.</returns>
        /// <exception cref="ArgumentException">
        ///   The Buffer is a Structured Buffer, but <c>StructureByteStride</c> is less than or equal to 0.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        ///   A Buffer with <see cref="CpuAccess.Read"/> cannot be created with initial data
        ///   (<paramref name="dataPointer"/> is not <see cref="IntPtr.Zero"/>).
        /// </exception>
        protected partial Buffer InitializeFromImpl(ref readonly BufferDescription description, BufferFlags bufferFlags, PixelFormat viewFormat, IntPtr dataPointer)
        {
            CheckRawBufferSize(description.SizeInBytes, bufferFlags);

            bufferDescription = description;
            nativeDescription = ConvertToNativeDescription(in description);

            ViewFlags = bufferFlags;
            InitCountAndViewFormat(out elementCount, ref viewFormat);
            ViewFormat = viewFormat;

            Recreate(dataPointer);

            GraphicsDevice?.RegisterBufferMemoryUsage(SizeInBytes);

            return this;

            /// <summary>
            ///   Returns a Direct3D 12 Resource Description for the Buffer.
            /// </summary>
            static ResourceDesc ConvertToNativeDescription(ref readonly BufferDescription bufferDescription)
            {
                var flags = ResourceFlags.None;
                var size = bufferDescription.SizeInBytes;

                // TODO: D3D12: For now, ensure size is multiple of ConstantBufferDataPlacementAlignment (for cbuffer views)
                size = MathUtil.AlignUp(size, D3D12.DefaultResourcePlacementAlignment);

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.UnorderedAccess))
                    flags |= ResourceFlags.AllowUnorderedAccess;

                return new ResourceDesc
                {
                    Dimension = ResourceDimension.Buffer,
                    Width = (ulong) size,
                    Height = 1,
                    DepthOrArraySize = 1,
                    MipLevels = 1,
                    Alignment = D3D12.DefaultResourcePlacementAlignment,

                    SampleDesc = { Count = 1, Quality = 0 },

                    Format = Format.FormatUnknown,
                    Layout = TextureLayout.LayoutRowMajor,
                    Flags = flags
                };
            }
        }

        /// <inheritdoc/>
        protected internal override void OnDestroyed(bool immediately = false)
        {
            CollectRetiredAllocations();

            GraphicsDevice?.RegisterBufferMemoryUsage(-SizeInBytes);

            // Released with the resource
            mappedMemory = null;

            base.OnDestroyed(immediately);
        }

        private void CreateAllocation() => Recreate(IntPtr.Zero);

        /// <summary>
        ///   Hands the native resource of an allocation to the device to release once the GPU is done with it.
        /// </summary>
        private void CollectAllocation(NativeAllocation allocation)
        {
            if (allocation.Resource.IsNotNull())
                GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.Frames.CurrentFrame, allocation.Resource);
        }

        private unsafe partial byte* MapImpl()
        {
            // Upload memory is written, never read: an empty read range
            var noRead = new D3D12Range { Begin = 0, End = 0 };
            void* memory = null;
            HResult result = CpuAccess == CpuAccess.Write
                ? NativeResource.Map(Subresource: 0, in noRead, ref memory)
                : NativeResource.Map(Subresource: 0, in NullRef<D3D12Range>(), ref memory);

            if (result.IsFailure)
                result.Throw();

            return (byte*) memory;
        }

        private partial void UnmapImpl()
        {
            NativeResource.Unmap(Subresource: 0, pWrittenRange: in NullRef<D3D12Range>());
        }

        /// <summary>
        ///   Replaces the native buffer with a new one initialized with the provided data, keeping the description.
        /// </summary>
        /// <param name="dataPointer">
        ///   The data pointer to the data to use to recreate the buffer with.
        ///   Specify <see cref="IntPtr.Zero"/> if no initial data is needed.
        /// </param>
        /// <exception cref="ArgumentException">
        ///   The Buffer is a Structured Buffer, but <c>StructureByteStride</c> is less than or equal to 0.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        ///   A Buffer with <see cref="CpuAccess.Read"/> cannot be created with initial data
        ///   (<paramref name="dataPointer"/> is not <see cref="IntPtr.Zero"/>).
        /// </exception>
        public void Recreate(IntPtr dataPointer)
        {
            ThrowIfMapped();

            bool hasInitData = dataPointer != IntPtr.Zero;

            // Final post-init state derived from the buffer's flags. Consumed by
            // CreateCommittedResource and the init-time copy-queue barrier — D3D12 creation
            // is a ResourceStates API. Runtime transitions go through LayoutTracker /
            // BarrierLayout in ResourceBarrierTransition.
            var bufferFlags = bufferDescription.BufferFlags;
            var desiredResourceState = ResourceStates.Common;

            if (bufferFlags.HasFlag(BufferFlags.ConstantBuffer))
                desiredResourceState |= ResourceStates.VertexAndConstantBuffer;

            if (bufferFlags.HasFlag(BufferFlags.IndexBuffer))
                desiredResourceState |= ResourceStates.IndexBuffer;

            if (bufferFlags.HasFlag(BufferFlags.VertexBuffer))
                desiredResourceState |= ResourceStates.VertexAndConstantBuffer;

            if (bufferFlags.HasFlag(BufferFlags.ShaderResource))
                desiredResourceState |= ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource;

            if (bufferFlags.HasFlag(BufferFlags.StructuredBuffer))
            {
                if (bufferDescription.StructureByteStride <= 0)
                    throw new ArgumentException("Element size cannot be less or equal 0 for structured buffer");
            }

            if (bufferFlags.HasFlag(BufferFlags.ArgumentBuffer))
                desiredResourceState |= ResourceStates.IndirectArgument;

            var heapType = HeapType.Default;
            if (CpuAccess == CpuAccess.Read)
            {
                // Per our own definition of staging resource (read-back only)
                if (hasInitData)
                    throw new InvalidOperationException("D3D12: Staging buffers can't be created with initial data.");

                heapType = HeapType.Readback;
                desiredResourceState = ResourceStates.CopyDest;
            }
            else if (CpuAccess == CpuAccess.Write)
            {
                heapType = HeapType.Upload;
                desiredResourceState = ResourceStates.GenericRead;
            }

            // TODO: D3D12: Move to a global allocator in bigger committed resources
            var heap = new HeapProperties { Type = heapType };

            var initialResourceState = heapType != HeapType.Default ? desiredResourceState : ResourceStates.Common;

            // If the resource must be initialized with data, it is initially in the state
            // CopyDest so we can copy from an upload buffer
            //if (hasInitData)
            //    initialResourceState = ResourceStates.CopyDest;

            NativeAllocationCount++;

            HResult result = GraphicsDevice.NativeDevice.CreateCommittedResource(in heap, HeapFlags.None, in nativeDescription,
                                                                                 initialResourceState, pOptimizedClearValue: null,
                                                                                 out ComPtr<ID3D12Resource> buffer);
            if (result.IsFailure)
                result.Throw();

            // Defer-release the previous native resource — SetNativeDeviceChild otherwise
            // leaks the prior ref on repeated Recreate. Avoid OnDestroyed so Destroyed doesn't fire.
            if (NativeDeviceChild.IsNotNull())
            {
                GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.Frames.CurrentFrame, NativeResource);
                UnsetNativeDeviceChild();
                OrphanPendingUpload();
            }

            SetNativeDeviceChild(buffer.AsDeviceChild());
            GPUVirtualAddress = NativeResource.GetGPUVirtualAddress();

            if (heapType == HeapType.Upload)
            {
                if (hasInitData)
                {
                    // An upload (dynamic) Buffer: We map and write the initial data, but leave the
                    // buffer in the same state so it can be mapped again anytime
                    void* uploadMemory = null;
                    result = NativeResource.Map(Subresource: 0, ref NullRef<D3D12Range>(), ref uploadMemory);

                    if (result.IsFailure)
                        result.Throw();

                    MemoryUtilities.CopyWithAlignmentFallback(uploadMemory, (void*) dataPointer, (uint) SizeInBytes);

                    NativeResource.Unmap(Subresource: 0, pWrittenRange: ref NullRef<D3D12Range>());
                }
            }
            else if (heapType == HeapType.Default && hasInitData)
            {
                // Buffers implicitly promote to CopyDest and decay back to Common at the end of the submission: no barriers
                var uploader = GraphicsDevice.Uploader;
                var lane = uploader.LaneFor(SizeInBytes);
                var uploadMemory = lane.AllocateUploadMemory(SizeInBytes, alignment: 0, out var uploadBuffer, out var uploadOffset);
                MemoryUtilities.CopyWithAlignmentFallback((void*) uploadMemory, (void*) dataPointer, (uint) SizeInBytes);

                lock (uploader.Lock)
                {
                    lane.Record()->CopyBufferRegion(NativeResource, DstOffset: 0, uploadBuffer.Resource, (ulong) uploadOffset, (ulong) SizeInBytes);
                    lane.Add(this, layout: null, SizeInBytes, uploadBuffer);
                }
            }

            // A default-heap Buffer starts in Common, an Upload or Readback one in the state it was created in
            // (GenericRead or CopyDest)
            LayoutTracker.Initialize(heapType == HeapType.Default
                ? BarrierLayout.Common
                : BarrierMapping.ToBarrierLayout(desiredResourceState), 1);

            NativeShaderResourceView = GetShaderResourceView(ViewFormat);
            NativeUnorderedAccessView = GetUnorderedAccessView(ViewFormat);
        }

        /// <summary>
        ///   Gets a <see cref="CpuDescriptorHandle"/> for a Shader Resource View over this Buffer
        ///   for a particular <see cref="PixelFormat"/>.
        /// </summary>
        /// <param name="viewFormat">The view format.</param>
        /// <returns>A <see cref="CpuDescriptorHandle"/> for the Shader Resource View.</returns>
        /// <remarks>
        ///   The <see cref="Buffer"/> must have been declared with <see cref="BufferFlags.ShaderResource"/>.
        ///   The Shader Resource View is kept by this Buffer and will be disposed when this Buffer is disposed.
        /// </remarks>
        internal CpuDescriptorHandle GetShaderResourceView(PixelFormat viewFormat)
        {
            CpuDescriptorHandle srv = default;

            if (ViewFlags.HasFlag(BufferFlags.ShaderResource))
            {
                // The DXIL produced by mesa's spirv_to_dxil lowers SPIR-V SSBOs to ByteAddressBuffer
                // (DXIL_RESOURCE_KIND_RAW_BUFFER) regardless of whether the original SDSL declared
                // them as StructuredBuffer<T>. Binding a structured-buffer SRV (StructureByteStride > 0)
                // to a ByteAddressBuffer DXIL slot has undefined access bounds per the D3D12 spec —
                // observed clamp on NVIDIA is NumElements * 16 bytes, hiding ~3/4 of the buffer.
                // Always emit raw SRVs for buffers flagged as ShaderResource so byte-addressed
                // access from DXIL covers the full buffer.
                bool useRawView = ViewFlags.HasFlag(BufferFlags.RawBuffer)
                    || ViewFlags.HasFlag(BufferFlags.StructuredBuffer);

                var description = new ShaderResourceViewDesc
                {
                    Shader4ComponentMapping = 0x00001688,
                    Format = useRawView ? Format.FormatR32Typeless : (Format) viewFormat,
                    ViewDimension = SrvDimension.Buffer,
                    Buffer = new()
                    {
                        FirstElement = 0,
                        NumElements = useRawView
                            ? (uint) (SizeInBytes / 4)
                            : (uint) ElementCount,
                        Flags = useRawView ? BufferSrvFlags.Raw : BufferSrvFlags.None,
                        StructureByteStride = useRawView ? 0u : (uint) StructureByteStride,
                    }
                };

                srv = GraphicsDevice.ShaderResourceViewAllocator.Allocate();
                NativeDevice.CreateShaderResourceView(NativeResource, in description, srv);
            }
            return srv;
        }

        /// <summary>
        ///   Gets a <see cref="CpuDescriptorHandle"/> for a Unordered Access View over this Buffer
        ///   for a particular <see cref="PixelFormat"/>.
        /// </summary>
        /// <param name="pixelFormat">The view format.</param>
        /// <returns>A <see cref="CpuDescriptorHandle"/> for the Unordered Access View.</returns>
        /// <remarks>
        ///   The <see cref="Buffer"/> must have been declared with <see cref="BufferFlags.UnorderedAccess"/>.
        ///   The Render Target View is kept by this Buffer and will be disposed when this Buffer is disposed.
        /// </remarks>
        internal CpuDescriptorHandle GetUnorderedAccessView(PixelFormat viewFormat)
        {
            CpuDescriptorHandle uav = default;

            if (ViewFlags.HasFlag(BufferFlags.UnorderedAccess))
            {
                // Mesa's spirv_to_dxil emits writable SSBOs as RWByteAddressBuffer; mirror the
                // SRV-side decision and always use raw UAV views for structured / raw buffers.
                bool useRawView = ViewFlags.HasFlag(BufferFlags.RawBuffer)
                    || ViewFlags.HasFlag(BufferFlags.StructuredBuffer);

                var description = new UnorderedAccessViewDesc
                {
                    Format = useRawView ? Format.FormatR32Typeless : (Format) viewFormat,
                    ViewDimension = UavDimension.Buffer,
                    Buffer = new()
                    {
                        FirstElement = 0,
                        NumElements = useRawView
                            ? (uint) (SizeInBytes / 4)
                            : (uint) ElementCount,
                        Flags = useRawView ? BufferUavFlags.Raw : BufferUavFlags.None,
                        StructureByteStride = useRawView ? 0u : (uint) StructureByteStride,
                        CounterOffsetInBytes = 0
                    }
                };

                uav = GraphicsDevice.UnorderedAccessViewAllocator.Allocate(1);

                // TODO: Manage counter value here if Buffer has 'Counter' or 'Append' flag
                // if (Flags == BufferFlags.StructuredAppendBuffer || Flags == BufferFlags.StructuredCounterBuffer))
                NativeDevice.CreateUnorderedAccessView(NativeResource, pCounterResource: null, in description, uav);
            }
            return uav;
        }
    }
}
#endif
