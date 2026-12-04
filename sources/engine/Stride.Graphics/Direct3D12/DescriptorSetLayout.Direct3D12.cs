// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Shaders;

#if STRIDE_GRAPHICS_API_DIRECT3D12

using Silk.NET.Direct3D12;
using Silk.NET.DXGI;

namespace Stride.Graphics;

public partial class DescriptorSetLayout
{
    /// <summary>
    ///   Predefined binding slot for immutable Sampler Descriptors (like the ones defined in Shaders).
    /// </summary>
    internal const int IMMUTABLE_SAMPLER_BINDING_OFFSET = -1;

    private readonly int[] bindingOffsets;

    /// <summary>
    ///   Gets the number of Shader Resource Views (SRVs) and Unordered Access Views (UAVs) in the Descriptor Set layout.
    /// </summary>
    internal int SrvCount { get; private set; }

    /// <summary>
    ///   Gets the number of Samplers in the Descriptor Set layout.
    /// </summary>
    internal int SamplerCount { get; private set; }

    /// <summary>
    ///   Gets a mapping the binding slots with the binding offset of the Descriptor in each slot.
    /// </summary>
    /// <remarks>
    ///   <para>
    ///     The binding offset refers to the offset from the starting handle (either <see cref="SrvStart"/>
    ///     or <see cref="SamplerStart"/>) where the Descriptor of each slot is located.
    ///   </para>
    ///   <para>
    ///     For the binding slots that represent immutable Samplers (like those defined in the Shader itself),
    ///     the binding offset is <c>-1</c>.
    ///   </para>
    ///   <para>
    ///     The offsets in this array starts with the binding offsets of the Samplers, then the
    ///     binding offsets of Shader Resource Views (SRVs), Unordered Access Views (UAVs),
    ///     and Constant Buffer Views (CBVs) follows.
    ///   </para>
    /// </remarks>
    internal ReadOnlySpan<int> BindingOffsets => bindingOffsets;

    private readonly bool[] unorderedAccessSlots;

    /// <summary>
    ///   Gets, for each binding slot, whether the slot holds an Unordered Access View (UAV).
    /// </summary>
    internal ReadOnlySpan<bool> UnorderedAccessSlots => unorderedAccessSlots;

    /// <summary>
    ///   Initializes a new instance of the <see cref="DescriptorSetLayout"/> class.
    /// </summary>
    /// <param name="device">The Graphics Device.</param>
    /// <param name="builder">
    ///   A <see cref="DescriptorSetLayoutBuilder"/> object containing the definitions of the bound Graphics Resources.
    /// </param>
    private DescriptorSetLayout(GraphicsDevice device, DescriptorSetLayoutBuilder builder)
    {
        bindingOffsets = new int[builder.ElementCount];
        unorderedAccessSlots = new bool[builder.ElementCount];

        int currentBindingOffset = 0;
        foreach (var entry in builder.Entries)
        {
            // We will both setup BindingOffsets and increment SamplerCount/SrvCount at the same time
            if (entry.Class == EffectParameterClass.Sampler)
            {
                for (int i = 0; i < entry.ArraySize; ++i)
                    bindingOffsets[currentBindingOffset++] = entry.ImmutableSampler is not null
                        ? IMMUTABLE_SAMPLER_BINDING_OFFSET
                        : SamplerCount++ * device.SamplerHandleIncrementSize;
            }
            else // SRV or UAV
            {
                for (int i = 0; i < entry.ArraySize; ++i)
                {
                    unorderedAccessSlots[currentBindingOffset] = entry.Class == EffectParameterClass.UnorderedAccessView;
                    bindingOffsets[currentBindingOffset++] = SrvCount++ * device.SrvHandleIncrementSize;
                }
            }
        }

        NullDescriptorsStart = CreateNullDescriptors(device, builder, SrvCount);
    }

    /// <summary>
    ///   A CPU-only handle to a null Descriptor for each Shader Resource View (SRV), Unordered Access View (UAV),
    ///   and Constant Buffer View (CBV) slot, of the dimension the Shader declares, in the order of the slots.
    /// </summary>
    /// <remarks>
    ///   A new <see cref="DescriptorSet"/> starts as a copy of them. The Descriptor Pool is reused without being cleared,
    ///   so a slot that is never set would otherwise keep a Descriptor of an earlier frame, often of a released Graphics Resource.
    ///   A GPU usually reads it without harm, but WARP follows it into freed memory and removes the device.
    /// </remarks>
    internal CpuDescriptorHandle NullDescriptorsStart { get; }

    private static unsafe CpuDescriptorHandle CreateNullDescriptors(GraphicsDevice device, DescriptorSetLayoutBuilder builder, int count)
    {
        if (count == 0)
            return default;

        var nativeDevice = device.NativeDevice;
        var start = device.ShaderResourceViewAllocator.Allocate(count);
        var handle = start;

        foreach (var entry in builder.Entries)
        {
            if (entry.Class == EffectParameterClass.Sampler)
                continue;

            for (int i = 0; i < entry.ArraySize; ++i)
            {
                switch (entry.Class)
                {
                    case EffectParameterClass.ConstantBuffer:
                        nativeDevice.CreateConstantBufferView((ConstantBufferViewDesc*) null, handle);
                        break;

                    case EffectParameterClass.UnorderedAccessView:
                        var uavDescription = GetNullUnorderedAccessViewDescription(entry.Type);
                        nativeDevice.CreateUnorderedAccessView((ID3D12Resource*) null, (ID3D12Resource*) null, in uavDescription, handle);
                        break;

                    default:
                        var srvDescription = GetNullShaderResourceViewDescription(entry.Type);
                        nativeDevice.CreateShaderResourceView((ID3D12Resource*) null, in srvDescription, handle);
                        break;
                }

                handle.Ptr += (nuint) device.SrvHandleIncrementSize;
            }
        }

        return start;
    }

    // A null Descriptor needs a valid format and the view dimension the Shader declares.
    // Structured and byte-address Buffers are raw views, as in Buffer.GetShaderResourceView.
    private static ShaderResourceViewDesc GetNullShaderResourceViewDescription(EffectParameterType type)
    {
        var description = new ShaderResourceViewDesc
        {
            Format = Format.FormatR8G8B8A8Unorm,
            Shader4ComponentMapping = 0x00001688 // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING
        };

        switch (type)
        {
            case EffectParameterType.Texture1D:
                description.ViewDimension = SrvDimension.Texture1D;
                description.Texture1D.MipLevels = 1;
                break;
            case EffectParameterType.Texture1DArray:
                description.ViewDimension = SrvDimension.Texture1Darray;
                description.Texture1DArray.MipLevels = 1;
                description.Texture1DArray.ArraySize = 1;
                break;
            case EffectParameterType.Texture2DArray:
                description.ViewDimension = SrvDimension.Texture2Darray;
                description.Texture2DArray.MipLevels = 1;
                description.Texture2DArray.ArraySize = 1;
                break;
            case EffectParameterType.Texture2DMultisampled:
                description.ViewDimension = SrvDimension.Texture2Dms;
                break;
            case EffectParameterType.Texture2DMultisampledArray:
                description.ViewDimension = SrvDimension.Texture2Dmsarray;
                description.Texture2DMSArray.ArraySize = 1;
                break;
            case EffectParameterType.Texture3D:
                description.ViewDimension = SrvDimension.Texture3D;
                description.Texture3D.MipLevels = 1;
                break;
            case EffectParameterType.TextureCube:
                description.ViewDimension = SrvDimension.Texturecube;
                description.TextureCube.MipLevels = 1;
                break;
            case EffectParameterType.TextureCubeArray:
                description.ViewDimension = SrvDimension.Texturecubearray;
                description.TextureCubeArray.MipLevels = 1;
                description.TextureCubeArray.NumCubes = 1;
                break;
            case EffectParameterType.Buffer:
            case EffectParameterType.TextureBuffer:
                description.ViewDimension = SrvDimension.Buffer;
                break;
            case EffectParameterType.StructuredBuffer:
            case EffectParameterType.ByteAddressBuffer:
                description.ViewDimension = SrvDimension.Buffer;
                description.Format = Format.FormatR32Typeless;
                description.Buffer.Flags = BufferSrvFlags.Raw;
                break;
            default:
                description.ViewDimension = SrvDimension.Texture2D;
                description.Texture2D.MipLevels = 1;
                break;
        }

        return description;
    }

    private static UnorderedAccessViewDesc GetNullUnorderedAccessViewDescription(EffectParameterType type)
    {
        var description = new UnorderedAccessViewDesc { Format = Format.FormatR32Float };

        switch (type)
        {
            case EffectParameterType.RWTexture1D:
                description.ViewDimension = UavDimension.Texture1D;
                break;
            case EffectParameterType.RWTexture1DArray:
                description.ViewDimension = UavDimension.Texture1Darray;
                description.Texture1DArray.ArraySize = 1;
                break;
            case EffectParameterType.RWTexture2DArray:
                description.ViewDimension = UavDimension.Texture2Darray;
                description.Texture2DArray.ArraySize = 1;
                break;
            case EffectParameterType.RWTexture3D:
                description.ViewDimension = UavDimension.Texture3D;
                description.Texture3D.WSize = 1;
                break;
            case EffectParameterType.RWBuffer:
                description.ViewDimension = UavDimension.Buffer;
                break;
            case EffectParameterType.RWStructuredBuffer:
            case EffectParameterType.RWByteAddressBuffer:
            case EffectParameterType.AppendStructuredBuffer:
            case EffectParameterType.ConsumeStructuredBuffer:
                description.ViewDimension = UavDimension.Buffer;
                description.Format = Format.FormatR32Typeless;
                description.Buffer.Flags = BufferUavFlags.Raw;
                break;
            default:
                description.ViewDimension = UavDimension.Texture2D;
                break;
        }

        return description;
    }
}

#endif
