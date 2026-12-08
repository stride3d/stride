// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;

using static System.Runtime.CompilerServices.Unsafe;

namespace Stride.Graphics;

internal sealed unsafe partial class UploadBuffer
{
    /// <summary>
    ///   Gets the native buffer, in the upload heap.
    /// </summary>
    public ComPtr<ID3D12Resource> Resource { get; init; }
}

internal sealed unsafe partial class UploadBufferPool
{
    protected override UploadBuffer CreateBuffer(int size)
    {
        var heapProperties = new HeapProperties { Type = HeapType.Upload };
        var resourceDesc = new ResourceDesc
        {
            Dimension = ResourceDimension.Buffer,
            Width = (ulong) size,
            Height = 1,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Alignment = 0,
            SampleDesc = { Count = 1, Quality = 0 },
            Format = Format.FormatUnknown,
            Layout = TextureLayout.LayoutRowMajor,
            Flags = ResourceFlags.None
        };

        HResult result = device.NativeDevice.CreateCommittedResource(in heapProperties, HeapFlags.None, in resourceDesc,
                                                                     ResourceStates.GenericRead, pOptimizedClearValue: null,
                                                                     out ComPtr<ID3D12Resource> resource);
        if (result.IsFailure)
            result.Throw();

        void* mappedAddress = null;
        result = resource.Map(Subresource: 0, pReadRange: in NullRef<Silk.NET.Direct3D12.Range>(), ref mappedAddress);
        if (result.IsFailure)
        {
            resource.Release();
            result.Throw();
        }

        return new UploadBuffer { Resource = resource, MappedAddress = (nint) mappedAddress, Size = size };
    }

    protected override void DestroyBuffer(UploadBuffer buffer)
    {
        buffer.Resource.Unmap(Subresource: 0, pWrittenRange: (Silk.NET.Direct3D12.Range*) null);
        buffer.Resource.Release();
    }
}

#endif
