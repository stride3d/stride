// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11

using System;

using Silk.NET.Core.Native;
using Silk.NET.DXGI;
using Silk.NET.Direct3D11;

using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics
{
    public unsafe partial class Buffer
    {
        // Internal Direct3D 11 Buffer
        private ID3D11Buffer* nativeBuffer;

        // Internal Direct3D 11 Buffer description
        private BufferDesc nativeDescription;

        /// <summary>
        ///   For a transient vertex Buffer on feature levels 9.x, the index Buffer with the same data that
        ///   <see cref="CommandList.SetIndexBuffer"/> binds instead: those feature levels can't bind one Buffer as both.
        /// </summary>
        internal Buffer TransientIndexBuffer;


        /// <summary>
        ///   Gets the internal Direct3D 11 Buffer.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        internal ComPtr<ID3D11Buffer> NativeBuffer => ToComPtr(nativeBuffer);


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
        /// <exception cref="ArgumentException">Element size (<c>StructureByteStride</c>) must be greater than zero for Structured Buffers.</exception>
        protected partial Buffer InitializeFromImpl(ref readonly BufferDescription description, BufferFlags viewFlags, PixelFormat viewFormat, IntPtr dataPointer)
        {
            CheckRawBufferSize(description.SizeInBytes, viewFlags);

            bufferDescription = description;
            nativeDescription = ConvertToNativeDescription(in description);

            ViewFlags = viewFlags;
            InitCountAndViewFormat(out elementCount, ref viewFormat);
            ViewFormat = viewFormat;

            // Direct3D 11 has typed UAVs only from feature level 11_0, and only for some formats; otherwise creating the view fails with E_INVALIDARG.
            bool isTypedUnorderedAccess = viewFlags.HasFlag(BufferFlags.UnorderedAccess) && viewFormat != PixelFormat.None && !viewFlags.HasFlag(BufferFlags.RawBuffer);
            if (isTypedUnorderedAccess && !GraphicsDevice.Features[viewFormat].FormatSupport.HasFlag(FormatSupport.TypedUnorderedAccessView))
                throw new NotSupportedException($"This device has no typed unordered access for {viewFormat} (RWBuffer<T> in a shader). Typed UAVs need {GraphicsProfile.Level_11_0} or later; the device runs {GraphicsDevice.Features.CurrentProfile}.");

            var subresourceData = dataPointer != 0 ? new SubresourceData(dataPointer.ToPointer()) : default;

            var buffer = NullComPtr<ID3D11Buffer>();

            HResult result = dataPointer == 0
                ? NativeDevice.CreateBuffer(in nativeDescription, pInitialData: null, ref buffer)
                : NativeDevice.CreateBuffer(in nativeDescription, in subresourceData, ref buffer);

            if (result.IsFailure)
                result.Throw();

            // Store the Buffer as a native device child, taking ownership of it. No need to call AddRef()
            nativeBuffer = buffer.Handle;
            SetNativeDeviceChild(buffer.AsDeviceChild());

            // Staging resource don't have any views
            if (nativeDescription.Usage != Silk.NET.Direct3D11.Usage.Staging)
                InitializeViews();

            GraphicsDevice.RegisterBufferMemoryUsage(SizeInBytes);

            return this;


            /// <summary>
            ///   Returns a <see cref="BufferDesc"/> from the buffer's description.
            /// </summary>
            /// <exception cref="ArgumentException">Element size (<c>StructureByteStride</c>) must be greater than zero for Structured Buffers.</exception>
            static BufferDesc ConvertToNativeDescription(ref readonly BufferDescription bufferDescription)
            {
                var bufferDesc = new BufferDesc
                {
                    ByteWidth = (uint) bufferDescription.SizeInBytes,
                    StructureByteStride = (uint) bufferDescription.StructureByteStride,
                    CPUAccessFlags = (uint) GetCpuAccessFlagsFromCpuAccess(bufferDescription.CpuAccess),
                    BindFlags = 0,
                    Usage = GetUsageFromCpuAccess(bufferDescription.CpuAccess)
                };

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.ConstantBuffer))
                {
                    bufferDesc.BindFlags |= (uint) BindFlag.ConstantBuffer;
                    bufferDesc.StructureByteStride = (uint) bufferDescription.StructureByteStride + (16 - ((uint) bufferDescription.StructureByteStride % 16));
                    bufferDesc.CPUAccessFlags = (uint) CpuAccessFlag.Write;
                }

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.IndexBuffer))
                    bufferDesc.BindFlags |= (uint) BindFlag.IndexBuffer;

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.VertexBuffer))
                    bufferDesc.BindFlags |= (uint) BindFlag.VertexBuffer;

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.RenderTarget))
                    bufferDesc.BindFlags |= (uint) BindFlag.RenderTarget;

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.ShaderResource))
                    bufferDesc.BindFlags |= (uint) BindFlag.ShaderResource;

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.UnorderedAccess))
                    bufferDesc.BindFlags |= (uint) BindFlag.UnorderedAccess;

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.StructuredBuffer))
                {
                    bufferDesc.MiscFlags |= (uint) BufferFlags.StructuredBuffer;
                    if (bufferDescription.StructureByteStride <= 0)
                        throw new ArgumentException("Element size must be greater than zero for structured buffers");
                }

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.RawBuffer))
                    bufferDesc.MiscFlags |= (uint) ResourceMiscFlag.BufferAllowRawViews;

                if (bufferDescription.BufferFlags.HasFlag(BufferFlags.ArgumentBuffer))
                    bufferDesc.MiscFlags |= (uint) ResourceMiscFlag.DrawindirectArgs;

                if (bufferDesc.Usage == Silk.NET.Direct3D11.Usage.Dynamic)
                {
                    bufferDesc.CPUAccessFlags = (uint) CpuAccessFlag.Write;
                    if (bufferDesc.BindFlags == 0)
                        bufferDesc.BindFlags = (uint) BindFlag.ConstantBuffer;
                }

                return bufferDesc;
            }
        }

        /// <inheritdoc/>
        protected internal override void OnDestroyed(bool immediately = false)
        {
            if (IsMapped)
                UnmapImpl();
            mappedMemory = null;

            // As we both track the native buffer and the native device child (they are the same),
            // no need to Release() both
            SafeRelease(ref nativeBuffer);
            UnsetNativeDeviceChild();
            DisposeTextureCopies();

            GraphicsDevice.RegisterBufferMemoryUsage(-SizeInBytes);

            base.OnDestroyed(immediately);
        }

        private unsafe partial byte* MapImpl()
        {
            // Only MapMemory gets here, for a Read Buffer, as the device has no GraphicsDeviceFeatures.HasBufferMapping.
            // The map waits for the copies into it; a copy while it is mapped throws (see CommandList.CopyBufferImpl)
            ResolvePendingTextureCopies(doNotWait: false);

            MappedSubresource memory = default;
            HResult result = GraphicsDevice.NativeDeviceContext.Handle->Map((ID3D11Resource*) nativeBuffer, Subresource: 0, Silk.NET.Direct3D11.Map.ReadWrite, MapFlags: 0, ref memory);
            if (result.IsFailure)
                result.Throw();

            return (byte*) memory.PData;
        }

        private partial void UnmapImpl()
        {
            GraphicsDevice.NativeDeviceContext.Handle->Unmap((ID3D11Resource*) nativeBuffer, Subresource: 0);
        }

        /// <summary>
        ///   Replaces the native buffer with a new one initialized with the provided data, keeping the description.
        /// </summary>
        /// <param name="dataPointer">
        ///   The data pointer to the data to use to recreate the buffer with.
        ///   Specify <see cref="IntPtr.Zero"/> if no initial data is needed.
        /// </param>
        public void Recreate(IntPtr dataPointer)
        {
            var buffer = NullComPtr<ID3D11Buffer>();

            var subresourceData = dataPointer != 0 ? new SubresourceData(dataPointer.ToPointer()) : default;

            HResult result = dataPointer == 0
                ? NativeDevice.CreateBuffer(in nativeDescription, pInitialData: null, ref buffer)
                : NativeDevice.CreateBuffer(in nativeDescription, in subresourceData, ref buffer);

            if (result.IsFailure)
                result.Throw();

            // Store the Buffer as a native device child, taking ownership of it. No need to call AddRef()
            nativeBuffer = buffer.Handle;
            SetNativeDeviceChild(buffer.AsDeviceChild());

            // Staging resource don't have any views
            if (nativeDescription.Usage != Silk.NET.Direct3D11.Usage.Staging)
                InitializeViews();
        }

        /// <summary>
        ///   Gets a <see cref="ID3D11ShaderResourceView"/> for this Buffer for a particular <see cref="PixelFormat"/>.
        /// </summary>
        /// <param name="viewFormat">The view format.</param>
        /// <returns>A <see cref="ID3D11ShaderResourceView"/> for the particular view format.</returns>
        /// <remarks>
        ///   The <see cref="Buffer"/> must have been declared with <see cref="BufferFlags.ShaderResource"/>.
        ///   The Shader Resource View is kept by this Buffer and will be disposed when this Buffer is disposed.
        /// </remarks>
        internal ComPtr<ID3D11ShaderResourceView> GetShaderResourceView(PixelFormat viewFormat)
        {
            var srv = NullComPtr<ID3D11ShaderResourceView>();

            var bindFlags = (BindFlag) nativeDescription.BindFlags;

            if (bindFlags.HasFlag(BindFlag.ShaderResource))
            {
                var description = new ShaderResourceViewDesc
                {
                    Format = (Format) viewFormat,
                    ViewDimension = D3DSrvDimension.D3D11SrvDimensionBufferex,

                    BufferEx = new()
                    {
                        NumElements = (uint) ElementCount,
                        FirstElement = 0,
                        Flags = 0
                    }
                };

                if (ViewFlags.HasFlag(BufferFlags.RawBuffer))
                {
                    description.BufferEx.Flags |= (uint) BufferexSrvFlag.Raw;
                }

                HResult result = NativeDevice.CreateShaderResourceView(NativeResource, in description, ref srv);

                if (result.IsFailure)
                    result.Throw();
            }

            return srv;
        }

        /// <summary>
        ///   Gets a <see cref="ID3D11RenderTargetView" /> for this Buffer for a particular <see cref="PixelFormat"/>.
        /// </summary>
        /// <param name="pixelFormat">The view format.</param>
        /// <param name="width">The width in pixels of the Render Target View.</param>
        /// <returns>A <see cref="ID3D11RenderTargetView" /> for the particular view format.</returns>
        /// <remarks>
        ///   The <see cref="Buffer"/> must have been declared with <see cref="BufferFlags.RenderTarget"/>.
        ///   The Render Target View is kept by this Buffer and will be disposed when this Buffer is disposed.
        /// </remarks>
        internal ComPtr<ID3D11RenderTargetView> GetRenderTargetView(PixelFormat pixelFormat, int width)
        {
            var rtv = NullComPtr<ID3D11RenderTargetView>();

            var bindFlags = (BindFlag) nativeDescription.BindFlags;

            if (bindFlags.HasFlag(BindFlag.RenderTarget))
            {
                var description = new RenderTargetViewDesc
                {
                    Format = (Format) pixelFormat,
                    ViewDimension = RtvDimension.Buffer,

                    Buffer = new()
                    {
                        ElementWidth = (uint) (pixelFormat.SizeInBytes * width),
                        ElementOffset = 0
                    }
                };

                HResult result = NativeDevice.CreateRenderTargetView(NativeResource, in description, ref rtv);

                if (result.IsFailure)
                    result.Throw();
            }

            return rtv;
        }

        /// <inheritdoc/>
        protected override void OnNameChanged()
        {
            base.OnNameChanged();

            if (GraphicsDevice is not { IsProfilingSupported: true })
                return;

            if (NativeShaderResourceView.IsNotNull())
            {
                NativeShaderResourceView.SetDebugName(Name is null ? null : $"{Name} SRV");
            }
            if (NativeUnorderedAccessView.IsNotNull())
            {
                NativeUnorderedAccessView.SetDebugName(Name is null ? null : $"{Name} UAV");
            }
        }

        /// <summary>
        ///   Initializes the views associated with this <see cref="Buffer"/> (a <strong>Shader Resource View</strong> and an
        ///   <strong>Unordered Access View</strong>).
        /// </summary>
        private void InitializeViews()
        {
            var bindFlags = (BindFlag) nativeDescription.BindFlags;

            var srvFormat = ViewFormat;
            var uavFormat = ViewFormat;

            if (ViewFlags.HasFlag(BufferFlags.RawBuffer))
            {
                srvFormat = PixelFormat.R32_Typeless;
                uavFormat = PixelFormat.R32_Typeless;
            }

            if (bindFlags.HasFlag(BindFlag.ShaderResource))
            {
                NativeShaderResourceView = GetShaderResourceView(srvFormat);
            }

            if (bindFlags.HasFlag(BindFlag.UnorderedAccess))
            {
                var description = new UnorderedAccessViewDesc
                {
                    Format = (Format) uavFormat,
                    ViewDimension = UavDimension.Buffer,

                    Buffer = new()
                    {
                        NumElements = (uint) ElementCount,
                        FirstElement = 0,
                        Flags = 0
                    }
                };

                var bufferFlags = (BufferUavFlag) description.Buffer.Flags;

                if (ViewFlags.HasFlag(BufferFlags.RawBuffer))
                    bufferFlags |= BufferUavFlag.Raw;

                if (ViewFlags.HasFlag(BufferFlags.StructuredAppendBuffer))
                    bufferFlags |= BufferUavFlag.Append;

                if (ViewFlags.HasFlag(BufferFlags.StructuredCounterBuffer))
                    bufferFlags |= BufferUavFlag.Counter;

                description.Buffer = description.Buffer with { Flags = (uint) bufferFlags };

                var unorderedAccessView = NullComPtr<ID3D11UnorderedAccessView>();

                HResult result = NativeDevice.CreateUnorderedAccessView(NativeResource, in description, ref unorderedAccessView);

                if (result.IsFailure)
                    result.Throw();

                NativeUnorderedAccessView = unorderedAccessView;
            }
        }
    }
}

#endif
