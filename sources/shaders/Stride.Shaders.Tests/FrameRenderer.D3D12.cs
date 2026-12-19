// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;
using Silk.NET.Maths;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ShaderBytecode = Stride.Shaders.ShaderBytecode;
using ShaderStage = Stride.Shaders.ShaderStage;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Headless Direct3D 12 renderer: runs the DXIL that DxilCompiler made, with no window.
/// Renders into an offscreen target and reads it back, so it also works on display-less CI.
/// Resources are bound like the engine does: one descriptor per binding, at the register of its slot in register space 0.
/// Uses Silk.NET.
/// </summary>
public unsafe class D3D12FrameRenderer(uint width = 800, uint height = 600, ShaderBytecode[] stages = null) : FrameRenderer(width, height)
{
    private readonly ShaderBytecode[] stages = stages;

    private byte[] StageData(ShaderStage stage) => stages.First(s => s.Stage == stage).Data;

    // Shared across all tests: reuse is much faster than creating a device per test.
    private static D3D12 api;
    private static ComPtr<ID3D12Device> device;
    private static ComPtr<ID3D12InfoQueue> infoQueue;
    private static ComPtr<ID3D12CommandQueue> queue;
    private static ComPtr<ID3D12Fence> fence;
    private static ulong fenceValue;

    // Silk's ref ComPtr<T> overloads take the address without pinning, and a GC can move this object during the call:
    // create into a local, then copy it to the field.
    private ComPtr<ID3D12RootSignature> rootSignature;
    private ComPtr<ID3D12PipelineState> pipelineState;
    private ComPtr<ID3D12DescriptorHeap> descriptorHeap;
    private ComPtr<ID3D12DescriptorHeap> samplerHeap;

    // Everything created during a test, released in PresentAndFinish
    private readonly List<ComPtr<ID3D12Resource>> buffers = [];
    private readonly List<ComPtr<ID3D12Resource>> images = [];
    private readonly List<ComPtr<ID3D12DescriptorHeap>> heaps = [];
    // The buffer of each storage buffer, by key name, for ReadBuffer
    private readonly Dictionary<string, (ComPtr<ID3D12Resource> Buffer, ulong Size)> storageBuffers = new();

    private static void Check(int result, [CallerArgumentExpression(nameof(result))] string call = null)
    {
        if (result < 0)
            throw new InvalidOperationException($"{call} failed: 0x{result:X8}");
    }

    private static void EnsureSharedContext()
    {
        if (api != null)
            return;

        api = D3D12.GetApi();
        CreateDevice();

        if (device.QueryInterface(out ComPtr<ID3D12InfoQueue> createdInfoQueue) >= 0)
            infoQueue = createdInfoQueue;

        var queueDesc = new CommandQueueDesc { Type = CommandListType.Direct };
        Check(device.CreateCommandQueue(in queueDesc, out ComPtr<ID3D12CommandQueue> createdQueue));
        queue = createdQueue;

        Check(device.CreateFence(0, FenceFlags.None, out ComPtr<ID3D12Fence> createdFence));
        fence = createdFence;
    }

    public override void SetupTest()
    {
        EnsureSharedContext();
        // A test that threw can leave messages behind: they belong to it, not to this one
        if (infoQueue.Handle != null)
            infoQueue.ClearStoredMessages();
    }

    private static void CreateDevice()
    {
        // The debug layer is optional: it needs the Graphics Tools feature of Windows
        if (api.GetDebugInterface(out ComPtr<ID3D12Debug> debug) >= 0 && debug.Handle != null)
        {
            debug.EnableDebugLayer();
            debug.Dispose();
        }

        // WARP when software rendering is requested (the default unless STRIDE_TESTS_GPU=1, see Module),
        // otherwise the default adapter with WARP as fallback
        if (Environment.GetEnvironmentVariable("STRIDE_GRAPHICS_SOFTWARE_RENDERING") != "1")
        {
            var hardwareResult = api.CreateDevice(default(ComPtr<IUnknown>), D3DFeatureLevel.Level110, out ComPtr<ID3D12Device> hardwareDevice);
            if (hardwareResult >= 0)
            {
                device = hardwareDevice;
                return;
            }
        }

        using var dxgi = DXGI.GetApi(window: null);
        Check(dxgi.CreateDXGIFactory1<IDXGIFactory4>(out ComPtr<IDXGIFactory4> factory));
        Check(factory.EnumWarpAdapter(out ComPtr<IDXGIAdapter1> warpAdapter));
        var warpResult = api.CreateDevice(new ComPtr<IUnknown>((IUnknown*)warpAdapter.Handle), D3DFeatureLevel.Level110, out ComPtr<ID3D12Device> warpDevice);
        warpAdapter.Dispose();
        factory.Dispose();
        Check(warpResult);
        device = warpDevice;
    }

    private ComPtr<ID3D12Resource> CreateHostBuffer(ulong size, bool unorderedAccess, ReadOnlySpan<byte> data = default)
    {
        // CPU-visible memory that the GPU also reads and writes, so a buffer needs no upload or readback copy
        var heap = new HeapProperties
        {
            Type = HeapType.Custom,
            CPUPageProperty = CpuPageProperty.WriteBack,
            MemoryPoolPreference = MemoryPool.L0,
        };
        var desc = new ResourceDesc
        {
            Dimension = ResourceDimension.Buffer,
            Width = size,
            Height = 1,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = Format.FormatUnknown,
            SampleDesc = new SampleDesc(1, 0),
            Layout = TextureLayout.LayoutRowMajor,
            Flags = unorderedAccess ? ResourceFlags.AllowUnorderedAccess : ResourceFlags.None,
        };
        Check(device.CreateCommittedResource(in heap, HeapFlags.None, in desc, ResourceStates.Common, pOptimizedClearValue: null, out ComPtr<ID3D12Resource> buffer));
        if (!data.IsEmpty)
        {
            void* mapped = null;
            Check(buffer.Map(0, ref Unsafe.NullRef<Silk.NET.Direct3D12.Range>(), ref mapped));
            data.CopyTo(new Span<byte>(mapped, data.Length));
            buffer.Unmap(0, ref Unsafe.NullRef<Silk.NET.Direct3D12.Range>());
        }
        buffers.Add(buffer);
        return buffer;
    }

    private ComPtr<ID3D12Resource> CreateImage2D(uint imageWidth, uint imageHeight, ResourceFlags flags, ResourceStates initialState, ClearValue* clearValue = null)
    {
        var heap = new HeapProperties { Type = HeapType.Default };
        var desc = new ResourceDesc
        {
            Dimension = ResourceDimension.Texture2D,
            Width = imageWidth,
            Height = imageHeight,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = Format.FormatR8G8B8A8Unorm,
            SampleDesc = new SampleDesc(1, 0),
            Layout = TextureLayout.LayoutUnknown,
            Flags = flags,
        };
        Check(device.CreateCommittedResource(in heap, HeapFlags.None, in desc, initialState, clearValue, out ComPtr<ID3D12Resource> image));
        images.Add(image);
        return image;
    }

    private static void Transition(ComPtr<ID3D12GraphicsCommandList> commandList, ComPtr<ID3D12Resource> resource, ResourceStates before, ResourceStates after)
    {
        var barrier = new ResourceBarrier { Type = ResourceBarrierType.Transition };
        barrier.Transition.PResource = resource;
        barrier.Transition.Subresource = 0xFFFFFFFF;
        barrier.Transition.StateBefore = before;
        barrier.Transition.StateAfter = after;
        commandList.ResourceBarrier(1, in barrier);
    }

    private void OneTimeCommands(Action<ComPtr<ID3D12GraphicsCommandList>> record)
    {
        Check(device.CreateCommandAllocator(CommandListType.Direct, out ComPtr<ID3D12CommandAllocator> commandAllocator));

        // Silk's typed overload of CreateCommandList wants ID3D12Device10
        var commandListGuid = ID3D12GraphicsCommandList.Guid;
        void* created;
        Check(device.Handle->CreateCommandList(0, CommandListType.Direct, commandAllocator.Handle, null, &commandListGuid, &created));
        var commandList = new ComPtr<ID3D12GraphicsCommandList>((ID3D12GraphicsCommandList*)created);

        record(commandList);
        Check(commandList.Close());

        var list = (ID3D12CommandList*)commandList.Handle;
        queue.ExecuteCommandLists(1, &list);
        WaitForQueue();
        commandList.Dispose();
        commandAllocator.Dispose();
        CheckDebugLayer();
    }

    private static void WaitForQueue()
    {
        fenceValue++;
        Check(queue.Signal(fence, fenceValue));
        // A null event blocks until the fence reaches the value
        Check(fence.SetEventOnCompletion(fenceValue, null));
    }

    // Fails with what the debug layer reported as an error since the last call, when it is on
    private static void CheckDebugLayer()
    {
        if (infoQueue.Handle == null)
            return;

        var errors = new List<string>();
        var count = infoQueue.GetNumStoredMessages();
        for (ulong i = 0; i < count; i++)
        {
            nuint length = 0;
            infoQueue.GetMessageA(i, null, ref length);
            var bytes = new byte[(int)length];
            fixed (byte* bytesPtr = bytes)
            {
                var message = (Silk.NET.Direct3D12.Message*)bytesPtr;
                infoQueue.GetMessageA(i, message, ref length);
                if (message->Severity is MessageSeverity.Corruption or MessageSeverity.Error)
                    errors.Add(Marshal.PtrToStringAnsi((nint)message->PDescription) ?? "(no description)");
            }
        }
        infoQueue.ClearStoredMessages();

        if (errors.Count > 0)
            throw new InvalidOperationException($"The Direct3D 12 debug layer reported errors:{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
    }

    /// <summary>
    /// Creates one descriptor per reflection resource binding (register = SlotStart, space 0),
    /// filling contents from the matching test parameter when present, defaults otherwise.
    /// The descriptors of the samplers are in a second table with a heap of their own, as the engine's pipeline states have them.
    /// </summary>
    private void SetupDescriptors()
    {
        var parameterValues = new Dictionary<string, string>();
        foreach (var (parameterBinding, _, value) in MatchResourceParameters())
            parameterValues[parameterBinding.KeyInfo.KeyName] = value;

        var descriptorCount = 0u;
        var samplerCount = 0u;
        foreach (var binding in EffectReflection.ResourceBindings)
        {
            if (GetRangeType(binding) == DescriptorRangeType.Sampler)
                samplerCount++;
            else
                descriptorCount++;
        }

        var descriptorSize = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.CbvSrvUav);
        var samplerSize = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.Sampler);
        var descriptorHandle = default(CpuDescriptorHandle);
        var samplerHandle = default(CpuDescriptorHandle);
        if (descriptorCount > 0)
        {
            var heapDesc = new DescriptorHeapDesc { Type = DescriptorHeapType.CbvSrvUav, NumDescriptors = descriptorCount, Flags = DescriptorHeapFlags.ShaderVisible };
            Check(device.CreateDescriptorHeap(in heapDesc, out ComPtr<ID3D12DescriptorHeap> createdHeap));
            descriptorHeap = createdHeap;
            descriptorHandle = descriptorHeap.GetCPUDescriptorHandleForHeapStart();
        }
        if (samplerCount > 0)
        {
            var heapDesc = new DescriptorHeapDesc { Type = DescriptorHeapType.Sampler, NumDescriptors = samplerCount, Flags = DescriptorHeapFlags.ShaderVisible };
            Check(device.CreateDescriptorHeap(in heapDesc, out ComPtr<ID3D12DescriptorHeap> createdHeap));
            samplerHeap = createdHeap;
            samplerHandle = samplerHeap.GetCPUDescriptorHandleForHeapStart();
        }

        var ranges = new List<DescriptorRange>();
        var samplerRanges = new List<DescriptorRange>();

        foreach (var binding in EffectReflection.ResourceBindings)
        {
            var rangeType = GetRangeType(binding);
            var range = new DescriptorRange
            {
                RangeType = rangeType,
                NumDescriptors = 1,
                BaseShaderRegister = (uint)binding.SlotStart,
                RegisterSpace = 0,
            };

            parameterValues.TryGetValue(binding.KeyInfo.KeyName, out var value);
            switch (rangeType)
            {
                case DescriptorRangeType.Sampler:
                {
                    var samplerDesc = new SamplerDesc
                    {
                        Filter = Filter.MinMagMipLinear,
                        AddressU = TextureAddressMode.Wrap,
                        AddressV = TextureAddressMode.Wrap,
                        AddressW = TextureAddressMode.Wrap,
                        MaxAnisotropy = 1,
                        ComparisonFunc = ComparisonFunc.Never,
                        MaxLOD = float.MaxValue,
                    };
                    device.CreateSampler(in samplerDesc, samplerHandle);
                    samplerHandle.Ptr += samplerSize;
                    range.OffsetInDescriptorsFromTableStart = (uint)samplerRanges.Count;
                    samplerRanges.Add(range);
                    continue;
                }
                case DescriptorRangeType.Cbv:
                {
                    var data = value != null
                        ? BuildCBufferData(binding.RawName, value)
                        : new byte[FindCBuffer(binding.RawName).Size];
                    // A constant buffer view covers a multiple of 256 bytes
                    var size = Math.Max((ulong)(data.Length + 255) / 256 * 256, 256);
                    var buffer = CreateHostBuffer(size, unorderedAccess: false, data);
                    var cbvDesc = new ConstantBufferViewDesc { BufferLocation = buffer.GetGPUVirtualAddress(), SizeInBytes = (uint)size };
                    device.CreateConstantBufferView(in cbvDesc, descriptorHandle);
                    break;
                }
                case DescriptorRangeType.Srv or DescriptorRangeType.Uav when binding.Type is EffectParameterType.StructuredBuffer or EffectParameterType.RWStructuredBuffer
                                                                          or EffectParameterType.ByteAddressBuffer or EffectParameterType.RWByteAddressBuffer:
                {
                    var data = value != null ? ParseStructuredBufferData(value).Data : new byte[1024];
                    var unorderedAccess = rangeType == DescriptorRangeType.Uav;
                    var buffer = CreateHostBuffer((ulong)data.Length, unorderedAccess, data);
                    storageBuffers[binding.KeyInfo.KeyName] = (buffer, (ulong)data.Length);

                    // spirv_to_dxil reads and writes every buffer as a (RW)ByteAddressBuffer, so the views are raw
                    if (unorderedAccess)
                    {
                        var uavDesc = new UnorderedAccessViewDesc
                        {
                            Format = Format.FormatR32Typeless,
                            ViewDimension = UavDimension.Buffer,
                            Buffer = new BufferUav { FirstElement = 0, NumElements = (uint)(data.Length / sizeof(uint)), Flags = BufferUavFlags.Raw },
                        };
                        device.CreateUnorderedAccessView(buffer, default(ComPtr<ID3D12Resource>), in uavDesc, descriptorHandle);
                    }
                    else
                    {
                        var srvDesc = new ShaderResourceViewDesc
                        {
                            Shader4ComponentMapping = 0x00001688, // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING
                            Format = Format.FormatR32Typeless,
                            ViewDimension = SrvDimension.Buffer,
                            Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)(data.Length / sizeof(uint)), Flags = BufferSrvFlags.Raw },
                        };
                        device.CreateShaderResourceView(buffer, in srvDesc, descriptorHandle);
                    }
                    break;
                }
                case DescriptorRangeType.Srv when value != null && binding.Type is EffectParameterType.Texture or EffectParameterType.Texture2D:
                {
                    var color = ParseColor(value);
                    // The texture is filled from a buffer, one row of the 256 bytes that a row of a copy takes
                    var rowBuffer = CreateHostBuffer(256, unorderedAccess: false, new ReadOnlySpan<byte>(&color, sizeof(uint)));
                    var image = CreateImage2D(1, 1, ResourceFlags.None, ResourceStates.CopyDest);
                    OneTimeCommands(commandList =>
                    {
                        var destination = new TextureCopyLocation { Type = TextureCopyType.SubresourceIndex, PResource = image, SubresourceIndex = 0 };
                        var source = new TextureCopyLocation { Type = TextureCopyType.PlacedFootprint, PResource = rowBuffer };
                        source.PlacedFootprint.Footprint = new SubresourceFootprint { Format = Format.FormatR8G8B8A8Unorm, Width = 1, Height = 1, Depth = 1, RowPitch = 256 };
                        commandList.CopyTextureRegion(in destination, 0, 0, 0, in source, in Unsafe.NullRef<Box>());
                        Transition(commandList, image, ResourceStates.CopyDest, ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
                    });
                    var srvDesc = new ShaderResourceViewDesc
                    {
                        Shader4ComponentMapping = 0x00001688,
                        Format = Format.FormatR8G8B8A8Unorm,
                        ViewDimension = SrvDimension.Texture2D,
                        Texture2D = new Tex2DSrv { MipLevels = 1 },
                    };
                    device.CreateShaderResourceView(image, in srvDesc, descriptorHandle);
                    break;
                }
                case DescriptorRangeType.Srv or DescriptorRangeType.Uav when value != null && binding.Type is EffectParameterType.Buffer or EffectParameterType.RWBuffer:
                {
                    var color = ParseColor(value);
                    var unorderedAccess = rangeType == DescriptorRangeType.Uav;
                    var buffer = CreateHostBuffer(sizeof(uint), unorderedAccess, new ReadOnlySpan<byte>(&color, sizeof(uint)));
                    if (unorderedAccess)
                    {
                        var uavDesc = new UnorderedAccessViewDesc
                        {
                            Format = Format.FormatR8G8B8A8Unorm,
                            ViewDimension = UavDimension.Buffer,
                            Buffer = new BufferUav { FirstElement = 0, NumElements = 1 },
                        };
                        device.CreateUnorderedAccessView(buffer, default(ComPtr<ID3D12Resource>), in uavDesc, descriptorHandle);
                    }
                    else
                    {
                        var srvDesc = new ShaderResourceViewDesc
                        {
                            Shader4ComponentMapping = 0x00001688,
                            Format = Format.FormatR8G8B8A8Unorm,
                            ViewDimension = SrvDimension.Buffer,
                            Buffer = new BufferSrv { FirstElement = 0, NumElements = 1 },
                        };
                        device.CreateShaderResourceView(buffer, in srvDesc, descriptorHandle);
                    }
                    break;
                }
                default:
                    if (value != null)
                        throw new NotSupportedException($"The Direct3D 12 renderer does not support the {binding.Class} binding {binding.KeyInfo.KeyName} of type {binding.Type}");
                    CreateNullDescriptor(binding, descriptorHandle);
                    break;
            }

            range.OffsetInDescriptorsFromTableStart = (uint)ranges.Count;
            ranges.Add(range);
            descriptorHandle.Ptr += descriptorSize;
        }

        // One descriptor table with a range for each binding, like the engine's pipeline states, and one for the samplers
        var rangesArray = ranges.ToArray();
        var samplerRangesArray = samplerRanges.ToArray();
        ComPtr<ID3D10Blob> rootSignatureBlob = default;
        ComPtr<ID3D10Blob> errorBlob = default;
        fixed (DescriptorRange* rangesPtr = rangesArray)
        fixed (DescriptorRange* samplerRangesPtr = samplerRangesArray)
        {
            var parameters = stackalloc RootParameter[2];
            var parameterCount = 0u;
            if (rangesArray.Length > 0)
            {
                parameters[parameterCount++] = new RootParameter
                {
                    ParameterType = RootParameterType.TypeDescriptorTable,
                    ShaderVisibility = ShaderVisibility.All,
                    DescriptorTable = new RootDescriptorTable { NumDescriptorRanges = (uint)rangesArray.Length, PDescriptorRanges = rangesPtr },
                };
            }
            if (samplerRangesArray.Length > 0)
            {
                parameters[parameterCount++] = new RootParameter
                {
                    ParameterType = RootParameterType.TypeDescriptorTable,
                    ShaderVisibility = ShaderVisibility.All,
                    DescriptorTable = new RootDescriptorTable { NumDescriptorRanges = (uint)samplerRangesArray.Length, PDescriptorRanges = samplerRangesPtr },
                };
            }
            var rootSignatureDesc = new RootSignatureDesc
            {
                NumParameters = parameterCount,
                PParameters = parameterCount > 0 ? parameters : null,
                Flags = RootSignatureFlags.AllowInputAssemblerInputLayout,
            };
            var result = api.SerializeRootSignature(in rootSignatureDesc, D3DRootSignatureVersion.Version1, ref rootSignatureBlob, ref errorBlob);
            if (result < 0)
                throw new InvalidOperationException($"Serializing the root signature failed: {(errorBlob.Handle != null ? SilkMarshal.PtrToString((nint)errorBlob.GetBufferPointer()) : $"0x{result:X8}")}");
        }
        errorBlob.Dispose();

        var rootSignatureResult = device.CreateRootSignature(0, rootSignatureBlob.GetBufferPointer(), rootSignatureBlob.GetBufferSize(), out ComPtr<ID3D12RootSignature> createdRootSignature);
        rootSignatureBlob.Dispose();
        Check(rootSignatureResult);
        rootSignature = createdRootSignature;
    }

    private static DescriptorRangeType GetRangeType(EffectResourceBindingDescription binding) => binding.Class switch
    {
        EffectParameterClass.ConstantBuffer => DescriptorRangeType.Cbv,
        EffectParameterClass.Sampler => DescriptorRangeType.Sampler,
        EffectParameterClass.ShaderResourceView => DescriptorRangeType.Srv,
        EffectParameterClass.UnorderedAccessView => DescriptorRangeType.Uav,
        _ => throw new NotSupportedException($"Unsupported resource class {binding.Class}"),
    };

    // A descriptor that reads zeros and drops writes, like an unbound slot of Direct3D 11
    private static void CreateNullDescriptor(EffectResourceBindingDescription binding, CpuDescriptorHandle handle)
    {
        var format = Format.FormatR32G32B32A32Float;
        if (binding.Class == EffectParameterClass.UnorderedAccessView)
        {
            var uavDesc = new UnorderedAccessViewDesc { Format = format };
            switch (binding.Type)
            {
                case EffectParameterType.RWBuffer:
                    uavDesc.ViewDimension = UavDimension.Buffer;
                    break;
                case EffectParameterType.RWTexture1D:
                    uavDesc.ViewDimension = UavDimension.Texture1D;
                    break;
                case EffectParameterType.RWTexture2D:
                    uavDesc.ViewDimension = UavDimension.Texture2D;
                    break;
                case EffectParameterType.RWTexture3D:
                    uavDesc.ViewDimension = UavDimension.Texture3D;
                    uavDesc.Texture3D = new Tex3DUav { WSize = 1 };
                    break;
                default:
                    throw new NotSupportedException($"The Direct3D 12 renderer has no null view for {binding.Type}");
            }
            device.CreateUnorderedAccessView(default(ComPtr<ID3D12Resource>), default(ComPtr<ID3D12Resource>), in uavDesc, handle);
        }
        else
        {
            var srvDesc = new ShaderResourceViewDesc { Shader4ComponentMapping = 0x00001688, Format = format };
            switch (binding.Type)
            {
                case EffectParameterType.Buffer:
                    srvDesc.ViewDimension = SrvDimension.Buffer;
                    break;
                case EffectParameterType.Texture1D:
                    srvDesc.ViewDimension = SrvDimension.Texture1D;
                    srvDesc.Texture1D = new Tex1DSrv { MipLevels = 1 };
                    break;
                case EffectParameterType.Texture or EffectParameterType.Texture2D:
                    srvDesc.ViewDimension = SrvDimension.Texture2D;
                    srvDesc.Texture2D = new Tex2DSrv { MipLevels = 1 };
                    break;
                case EffectParameterType.Texture3D:
                    srvDesc.ViewDimension = SrvDimension.Texture3D;
                    srvDesc.Texture3D = new Tex3DSrv { MipLevels = 1 };
                    break;
                default:
                    throw new NotSupportedException($"The Direct3D 12 renderer has no null view for {binding.Type}");
            }
            device.CreateShaderResourceView(default(ComPtr<ID3D12Resource>), in srvDesc, handle);
        }
    }

    public override void RenderFrame(Span<byte> result)
    {
        SetupDescriptors();

        // Quad geometry, same as the D3D11 renderer
        ReadOnlySpan<float> vertices =
        [
            1f,  1f, 0f,  1.0f, 1.0f,
            1f, -1f, 0f,  1.0f, 0.0f,
            -1f,-1f, 0f,  0.0f, 0.0f,
            -1f, 1f, 1f,  0.0f, 1.0f,
        ];
        ReadOnlySpan<uint> indices = [0, 1, 3, 1, 2, 3];
        var vertexBuffer = CreateHostBuffer((ulong)(vertices.Length * sizeof(float)), unorderedAccess: false, MemoryMarshal.AsBytes(vertices));
        var indexBuffer = CreateHostBuffer((ulong)(indices.Length * sizeof(uint)), unorderedAccess: false, MemoryMarshal.AsBytes(indices));

        var vertexDxil = StageData(ShaderStage.Vertex);
        var pixelDxil = StageData(ShaderStage.Pixel);
        var geometryDxil = stages.FirstOrDefault(s => s.Stage == ShaderStage.Geometry)?.Data;

        // Input elements: POSITION/TEXCOORD from the quad buffer, other semantics from
        // per-instance single-element buffers built from "stream.SEMANTIC" test parameters.
        // spirv_to_dxil names the inputs of the vertex shader by location: TEXCOORDn.
        var texCoordName = Encoding.ASCII.GetBytes("TEXCOORD\0");
        var inputElements = new List<InputElementDesc>();
        var vertexBufferViews = new List<VertexBufferView>
        {
            new() { BufferLocation = vertexBuffer.GetGPUVirtualAddress(), SizeInBytes = (uint)(vertices.Length * sizeof(float)), StrideInBytes = 5 * sizeof(float) },
        };
        fixed (byte* texCoordNamePtr = texCoordName)
        {
            foreach (var attribute in EffectReflection.InputAttributes)
            {
                var semantic = attribute.SemanticIndex == 0 ? attribute.SemanticName : $"{attribute.SemanticName}{attribute.SemanticIndex}";
                var element = new InputElementDesc { SemanticName = texCoordNamePtr, SemanticIndex = (uint)attribute.Location };
                if (semantic.StartsWith("POSITION", StringComparison.OrdinalIgnoreCase))
                {
                    element.Format = Format.FormatR32G32B32Float;
                    element.AlignedByteOffset = 0;
                }
                else if (semantic.StartsWith("TEXCOORD", StringComparison.OrdinalIgnoreCase))
                {
                    element.Format = Format.FormatR32G32Float;
                    element.AlignedByteOffset = 3 * sizeof(float);
                }
                else
                {
                    var parameterValue = Parameters[$"stream.{semantic}"];
                    var floatValues = parameterValue.TrimStart('(').TrimEnd(')').Split(' ', StringSplitOptions.TrimEntries).Select(x => float.Parse(x, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
                    var streamData = new float[4];
                    floatValues.CopyTo(streamData, 0);
                    var streamBuffer = CreateHostBuffer(4 * sizeof(float), unorderedAccess: false, MemoryMarshal.AsBytes<float>(streamData));
                    element.Format = Format.FormatR32G32B32A32Float;
                    element.InputSlot = (uint)vertexBufferViews.Count;
                    element.InputSlotClass = InputClassification.PerInstanceData;
                    element.InstanceDataStepRate = 1;
                    vertexBufferViews.Add(new VertexBufferView { BufferLocation = streamBuffer.GetGPUVirtualAddress(), SizeInBytes = 4 * sizeof(float), StrideInBytes = 4 * sizeof(float) });
                }
                inputElements.Add(element);
            }

            // Offscreen color target + readback buffer, a row of the readback takes a multiple of 256 bytes
            var clearValue = new ClearValue { Format = Format.FormatR8G8B8A8Unorm };
            clearValue.Anonymous.Color[3] = 1;
            var colorImage = CreateImage2D(width, height, ResourceFlags.AllowRenderTarget, ResourceStates.RenderTarget, &clearValue);
            var rowPitch = (width * 4 + 255) / 256 * 256;
            var readbackBuffer = CreateHostBuffer(rowPitch * height, unorderedAccess: false);

            var rtvHeapDesc = new DescriptorHeapDesc { Type = DescriptorHeapType.Rtv, NumDescriptors = 1 };
            Check(device.CreateDescriptorHeap(in rtvHeapDesc, out ComPtr<ID3D12DescriptorHeap> rtvHeap));
            heaps.Add(rtvHeap);
            var rtvHandle = rtvHeap.GetCPUDescriptorHandleForHeapStart();
            device.CreateRenderTargetView(colorImage, in Unsafe.NullRef<RenderTargetViewDesc>(), rtvHandle);

            // Pipeline
            var inputElementsArray = inputElements.ToArray();
            fixed (InputElementDesc* inputElementsPtr = inputElementsArray)
            fixed (byte* vertexPtr = vertexDxil)
            fixed (byte* geometryPtr = geometryDxil)
            fixed (byte* pixelPtr = pixelDxil)
            {
                var pipelineDesc = new GraphicsPipelineStateDesc
                {
                    PRootSignature = rootSignature,
                    VS = new Silk.NET.Direct3D12.ShaderBytecode { PShaderBytecode = vertexPtr, BytecodeLength = (nuint)vertexDxil.Length },
                    PS = new Silk.NET.Direct3D12.ShaderBytecode { PShaderBytecode = pixelPtr, BytecodeLength = (nuint)pixelDxil.Length },
                    InputLayout = new InputLayoutDesc { PInputElementDescs = inputElementsPtr, NumElements = (uint)inputElementsArray.Length },
                    RasterizerState = new RasterizerDesc { FillMode = FillMode.Solid, CullMode = CullMode.None, DepthClipEnable = true },
                    SampleMask = uint.MaxValue,
                    PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                    NumRenderTargets = 1,
                    SampleDesc = new SampleDesc(1, 0),
                };
                if (geometryDxil != null)
                    pipelineDesc.GS = new Silk.NET.Direct3D12.ShaderBytecode { PShaderBytecode = geometryPtr, BytecodeLength = (nuint)geometryDxil.Length };
                pipelineDesc.BlendState.RenderTarget[0].RenderTargetWriteMask = 0xF;
                pipelineDesc.RTVFormats[0] = Format.FormatR8G8B8A8Unorm;
                var pipelineResult = device.CreateGraphicsPipelineState(in pipelineDesc, out ComPtr<ID3D12PipelineState> createdPipelineState);
                CheckDebugLayer();
                Check(pipelineResult);
                pipelineState = createdPipelineState;
            }

            var indexBufferView = new IndexBufferView { BufferLocation = indexBuffer.GetGPUVirtualAddress(), SizeInBytes = (uint)(indices.Length * sizeof(uint)), Format = Format.FormatR32Uint };
            var vertexBufferViewsArray = vertexBufferViews.ToArray();
            OneTimeCommands(commandList =>
            {
                commandList.SetGraphicsRootSignature(rootSignature);
                commandList.SetPipelineState(pipelineState);
                SetDescriptorTables(commandList, graphics: true);

                var viewport = new Silk.NET.Direct3D12.Viewport(0, 0, width, height, 0, 1);
                var scissor = new Box2D<int>(0, 0, (int)width, (int)height);
                commandList.RSSetViewports(1, in viewport);
                commandList.RSSetScissorRects(1, in scissor);
                commandList.OMSetRenderTargets(1, in rtvHandle, false, in Unsafe.NullRef<CpuDescriptorHandle>());
                var black = stackalloc float[4] { 0, 0, 0, 1 };
                commandList.ClearRenderTargetView(rtvHandle, black, 0, in Unsafe.NullRef<Box2D<int>>());

                commandList.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D10PrimitiveTopologyTrianglelist);
                fixed (VertexBufferView* vertexBufferViewsPtr = vertexBufferViewsArray)
                    commandList.IASetVertexBuffers(0, (uint)vertexBufferViewsArray.Length, vertexBufferViewsPtr);
                commandList.IASetIndexBuffer(in indexBufferView);
                commandList.DrawIndexedInstanced(6, 1, 0, 0, 0);

                Transition(commandList, colorImage, ResourceStates.RenderTarget, ResourceStates.CopySource);
                var destination = new TextureCopyLocation { Type = TextureCopyType.PlacedFootprint, PResource = readbackBuffer };
                destination.PlacedFootprint.Footprint = new SubresourceFootprint { Format = Format.FormatR8G8B8A8Unorm, Width = width, Height = height, Depth = 1, RowPitch = rowPitch };
                var source = new TextureCopyLocation { Type = TextureCopyType.SubresourceIndex, PResource = colorImage, SubresourceIndex = 0 };
                commandList.CopyTextureRegion(in destination, 0, 0, 0, in source, in Unsafe.NullRef<Box>());
            });

            void* mapped = null;
            Check(readbackBuffer.Map(0, ref Unsafe.NullRef<Silk.NET.Direct3D12.Range>(), ref mapped));
            for (var y = 0; y < height; y++)
                new ReadOnlySpan<byte>((byte*)mapped + y * rowPitch, (int)width * 4).CopyTo(result.Slice(y * (int)width * 4));
            readbackBuffer.Unmap(0, ref Unsafe.NullRef<Silk.NET.Direct3D12.Range>());
        }
    }

    // Binds the heaps and the root descriptor tables of the root signature
    private void SetDescriptorTables(ComPtr<ID3D12GraphicsCommandList> commandList, bool graphics)
    {
        var descriptorHeaps = stackalloc ID3D12DescriptorHeap*[2];
        var heapCount = 0u;
        if (descriptorHeap.Handle != null)
            descriptorHeaps[heapCount++] = descriptorHeap.Handle;
        if (samplerHeap.Handle != null)
            descriptorHeaps[heapCount++] = samplerHeap.Handle;
        if (heapCount > 0)
            commandList.Handle->SetDescriptorHeaps(heapCount, descriptorHeaps);

        var tableIndex = 0u;
        if (descriptorHeap.Handle != null)
        {
            var handle = descriptorHeap.GetGPUDescriptorHandleForHeapStart();
            if (graphics) commandList.SetGraphicsRootDescriptorTable(tableIndex++, handle);
            else commandList.SetComputeRootDescriptorTable(tableIndex++, handle);
        }
        if (samplerHeap.Handle != null)
        {
            var handle = samplerHeap.GetGPUDescriptorHandleForHeapStart();
            if (graphics) commandList.SetGraphicsRootDescriptorTable(tableIndex, handle);
            else commandList.SetComputeRootDescriptorTable(tableIndex, handle);
        }
    }

    public override void Compute()
    {
        SetupDescriptors();

        var computeDxil = StageData(ShaderStage.Compute);
        fixed (byte* dxilPtr = computeDxil)
        {
            var pipelineDesc = new ComputePipelineStateDesc
            {
                PRootSignature = rootSignature,
                CS = new Silk.NET.Direct3D12.ShaderBytecode { PShaderBytecode = dxilPtr, BytecodeLength = (nuint)computeDxil.Length },
            };
            var pipelineResult = device.CreateComputePipelineState(in pipelineDesc, out ComPtr<ID3D12PipelineState> createdPipelineState);
            CheckDebugLayer();
            Check(pipelineResult);
            pipelineState = createdPipelineState;
        }

        OneTimeCommands(commandList =>
        {
            commandList.SetComputeRootSignature(rootSignature);
            commandList.SetPipelineState(pipelineState);

            SetDescriptorTables(commandList, graphics: false);
            commandList.Dispatch(32, 32, 1);
        });
    }

    public override byte[] ReadBuffer(string resourceName)
    {
        var (buffer, size) = storageBuffers[FindResourceBinding(resourceName).KeyInfo.KeyName];
        void* mapped = null;
        Check(buffer.Map(0, ref Unsafe.NullRef<Silk.NET.Direct3D12.Range>(), ref mapped));
        var data = new ReadOnlySpan<byte>(mapped, (int)size).ToArray();
        buffer.Unmap(0, ref Unsafe.NullRef<Silk.NET.Direct3D12.Range>());
        return data;
    }

    public override void PresentAndFinish()
    {
        // Release only this test's resources; the device/queue are shared for the whole run
        WaitForQueue();

        foreach (var buffer in buffers) buffer.Dispose();
        foreach (var image in images) image.Dispose();
        foreach (var heap in heaps) heap.Dispose();
        pipelineState.Dispose();
        rootSignature.Dispose();
        descriptorHeap.Dispose();
        samplerHeap.Dispose();

        // The same renderer runs once per test header: reset so the next SetupTest starts clean
        buffers.Clear();
        images.Clear();
        heaps.Clear();
        storageBuffers.Clear();
        pipelineState = default;
        rootSignature = default;
        descriptorHeap = default;
        samplerHeap = default;
    }
}
