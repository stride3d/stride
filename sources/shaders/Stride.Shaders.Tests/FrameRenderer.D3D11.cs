using CommunityToolkit.HighPerformance;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D.Compilers;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;
using Silk.NET.Maths;
using Silk.NET.Windowing;
using Stride.Shaders;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Stride.Shaders.Parsers.Tests;



public class D3D11FrameRenderer(uint width = 800, uint height = 600) : FrameRenderer(width, height)
{
    IWindow? window;
    DXGI dxgi = null!;
    D3D11 d3d11 = null!;
    D3DCompiler compiler = null!;

    // Silk's ref ComPtr<T> overloads take the address without pinning, and a GC can move this object during the call:
    // create into a local, then copy it to the field.
    ComPtr<IDXGIFactory2> factory = default;
    ComPtr<IDXGISwapChain1> swapchain = default;
    ComPtr<ID3D11Device> device = default;
    ComPtr<ID3D11DeviceContext> deviceContext = default;
    ComPtr<ID3D11Buffer> vertexBuffer = default;
    ComPtr<ID3D11Buffer> indexBuffer = default;
    ComPtr<ID3D11VertexShader> vertexShader = default;
    ComPtr<ID3D11GeometryShader> geometryShader = default;
    ComPtr<ID3D11HullShader> hullShader = default;
    ComPtr<ID3D11DomainShader> domainShader = default;
    ComPtr<ID3D11PixelShader> pixelShader = default;
    ComPtr<ID3D11ComputeShader> computeShader = default;
    ComPtr<ID3D11InputLayout> inputLayout = default;

    // The buffers of "structuredbuffer.X" test parameters, by key name, for ReadBuffer
    readonly Dictionary<string, ComPtr<ID3D11Buffer>> structuredBuffers = new();

    //Vertex shaders are run on each vertex.
    public string VertexShaderSource = @"
struct vs_in {
    float3 position_local : POSITION;
    float2 texcoord : TEXCOORD;
};

struct vs_out {
    float2 texcoord : TEXCOORD;
    float4 position_clip : SV_POSITION;
};

vs_out main(vs_in input) {
    vs_out output = (vs_out)0;
    output.position_clip = float4(input.position_local, 1.0);
    output.texcoord = input.texcoord;
    return output;
}
        ";

    public string? ComputeShaderSource;

    public string? GeometryShaderSource;

    public string? HullShaderSource;

    public string? DomainShaderSource;

    //Fragment shaders are run on each fragment/pixel of the geometry.
    public string PixelShaderSource = @"
struct vs_out {
    float4 position_clip : SV_POSITION;
    float2 texcoord : TEXCOORD;
};

float4 main(vs_out input) : SV_TARGET {
    return float4( 1.0, 0.5, 0.2, 1.0 );
}
        ";

    private CancellationTokenSource cts;
    private Task infoQueueTask;

    //Vertex data, uploaded to the VBO.
    private static readonly float[] Vertices =
    [
        //X    Y      Z
        1f,  1f, 0f,  1.0f, 1.0f,
        1f, -1f, 0f,  1.0f, 0.0f,
        -1f,-1f, 0f,  0.0f, 0.0f,
        -1f, 1f, 1f,  0.0f, 1.0f,
    ];

    //Index data, uploaded to the EBO.
    private static readonly uint[] Indices =
    [
            0, 1, 3,
            1, 2, 3
    ];

    public unsafe ComPtr<ID3D10Blob> CompileShader(string shaderModel, string source)
    {
        ComPtr<ID3D10Blob> code = default;
        ComPtr<ID3D10Blob> errors = default;
        var sourceBytes = Encoding.ASCII.GetBytes(source);

        // Compile shader
        HResult hr = compiler.Compile
        (
            in sourceBytes[0],
            (nuint)sourceBytes.Length,
            nameof(source),
            null,
            ref Unsafe.NullRef<ID3DInclude>(),
            "main",
            shaderModel,
            0,
            0,
            ref code,
            ref errors
        );

        // Check for compilation errors.
        if (hr.IsFailure)
        {
            if (errors.Handle is not null)
            {
                Console.WriteLine(SilkMarshal.PtrToString((nint)errors.GetBufferPointer()));
            }

            hr.Throw();
        }

        errors.Dispose();

        return code;
    }

    public override unsafe void SetupTest()
    {
        var options = WindowOptions.Default;
        options.Size = new Vector2D<int>((int)width, (int)height);
        options.IsVisible = false;
        options.API = GraphicsAPI.None;
        window = Window.Create(options);
        window.Initialize();

        // Source for most of the code:
        // https://github.com/dotnet/Silk.NET/blob/main/examples/CSharp/Direct3D11%20Tutorials/Tutorial%201.2%20-%20Hello%20quad/Program.cs
        dxgi = DXGI.GetApi(window);
        d3d11 = D3D11.GetApi(window);
        compiler = D3DCompiler.GetApi();

        // Create our D3D11 logical device.
        // WARP when software rendering is requested (the default unless STRIDE_TESTS_GPU=1, see Module),
        // otherwise hardware with WARP as fallback. The Debug flag requires the D3D11 SDK layers
        // which may not be installed, so retry each driver type without it.
        var driverTypes = Environment.GetEnvironmentVariable("STRIDE_GRAPHICS_SOFTWARE_RENDERING") == "1"
            ? new[] { D3DDriverType.Warp }
            : new[] { D3DDriverType.Hardware, D3DDriverType.Warp };
        int hr = 0;
        var created = false;
        var debugEnabled = false;
        foreach (var driverType in driverTypes)
        {
            foreach (var flags in new[] { CreateDeviceFlag.Debug, default(CreateDeviceFlag) })
            {
                ComPtr<ID3D11Device> newDevice = default;
                ComPtr<ID3D11DeviceContext> newDeviceContext = default;
                hr = d3d11.CreateDevice
                (
                    default(ComPtr<IDXGIAdapter>),
                    driverType,
                    Software: default,
                    (uint)flags,
                    null,
                    0,
                    D3D11.SdkVersion,
                    ref newDevice,
                    null,
                    ref newDeviceContext
                );
                if (hr >= 0)
                {
                    device = newDevice;
                    deviceContext = newDeviceContext;
                    created = true;
                    debugEnabled = flags == CreateDeviceFlag.Debug;
                    break;
                }
            }
            if (created)
                break;
        }
        if (!created)
            SilkMarshal.ThrowHResult(hr);

        cts = new CancellationTokenSource();
        if (debugEnabled && OperatingSystem.IsWindows())
        {
            // Log debug messages for this device (given that we've enabled the debug flag). Don't do this in release code!
            infoQueueTask = device.SetInfoQueueCallback(msg => Console.WriteLine(SilkMarshal.PtrToString((nint)msg.PDescription)), cts.Token);
        }

        // Create our swapchain.
        var swapChainDesc = new SwapChainDesc1
        {
            BufferCount = 2, // double buffered
            Format = Format.FormatR8G8B8A8Unorm,
            BufferUsage = DXGI.UsageRenderTargetOutput,
            SwapEffect = SwapEffect.FlipDiscard,
            SampleDesc = new SampleDesc(1, 0)
        };

        // Create our DXGI factory to allow us to create a swapchain.
        factory = dxgi.CreateDXGIFactory<IDXGIFactory2>();

        // Create the swapchain.
        ComPtr<IDXGISwapChain1> newSwapchain = default;
        SilkMarshal.ThrowHResult
        (
            factory.CreateSwapChainForHwnd
            (
                device,
                window.Native!.DXHandle!.Value,
                in swapChainDesc,
                null,
                ref Unsafe.NullRef<IDXGIOutput>(),
                ref newSwapchain
            )
        );
        swapchain = newSwapchain;

        // Create our vertex buffer.
        var bufferDesc = new BufferDesc
        {
            ByteWidth = (uint)(Vertices.Length * sizeof(float)),
            Usage = Usage.Default,
            BindFlags = (uint)BindFlag.VertexBuffer,
        };

        fixed (float* vertexData = Vertices)
        {
            var subresourceData = new SubresourceData
            {
                PSysMem = vertexData
            };

            ComPtr<ID3D11Buffer> newVertexBuffer = default;
            SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, in subresourceData, ref newVertexBuffer));
            vertexBuffer = newVertexBuffer;
        }

        // Create our index buffer.
        bufferDesc = new BufferDesc
        {
            ByteWidth = (uint)(Indices.Length * sizeof(uint)),
            Usage = Usage.Default,
            BindFlags = (uint)BindFlag.IndexBuffer,
        };

        fixed (uint* indexData = Indices)
        {
            var subresourceData = new SubresourceData
            {
                PSysMem = indexData
            };

            ComPtr<ID3D11Buffer> newIndexBuffer = default;
            SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, in subresourceData, ref newIndexBuffer));
            indexBuffer = newIndexBuffer;
        }
    }

    public override void PresentAndFinish()
    {
        // Present the drawn image.
        swapchain.Present(1, 0);

        foreach (var buffer in structuredBuffers.Values)
            buffer.Dispose();
        structuredBuffers.Clear();

        cts.Cancel();
        try { infoQueueTask?.Wait(); } catch (AggregateException) { }
        cts.Dispose();

        window.Close();
        window.Dispose();
    }

    public override unsafe void Compute()
    {
        ComPtr<ID3D10Blob> computeCode = CompileShader("cs_5_0", ComputeShaderSource);

        // Create vertex shader.
        ComPtr<ID3D11ComputeShader> newComputeShader = default;
        SilkMarshal.ThrowHResult
        (
            device.CreateComputeShader
            (
                computeCode.GetBufferPointer(),
                computeCode.GetBufferSize(),
                ref Unsafe.NullRef<ID3D11ClassLinkage>(),
                ref newComputeShader
            )
        );
        computeShader = newComputeShader;

        deviceContext.CSSetShader(computeShader, ref Unsafe.NullRef<ComPtr<ID3D11ClassInstance>>(), 0);

        ApplyParameters(compute: true);

        deviceContext.Dispatch(32, 32, 1);

        computeCode.Dispose();
    }

    public override unsafe byte[] ReadBuffer(string resourceName)
    {
        var buffer = structuredBuffers[FindResourceBinding(resourceName).KeyInfo.KeyName];
        BufferDesc bufferDesc = default;
        buffer.GetDesc(ref bufferDesc);
        bufferDesc = new BufferDesc
        {
            ByteWidth = bufferDesc.ByteWidth,
            Usage = Usage.Staging,
            CPUAccessFlags = (uint)CpuAccessFlag.Read,
        };

        ComPtr<ID3D11Buffer> stagingBuffer = default;
        SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, null, ref stagingBuffer));
        deviceContext.CopyResource(stagingBuffer, buffer);

        MappedSubresource mappedResource = default;
        SilkMarshal.ThrowHResult(deviceContext.Map(stagingBuffer, 0, Map.MapRead, 0, ref mappedResource));
        var data = new Span<byte>(mappedResource.PData, (int)bufferDesc.ByteWidth).ToArray();
        deviceContext.Unmap(stagingBuffer, 0);
        stagingBuffer.Dispose();
        return data;
    }

    private unsafe void CompileAndSetupPipeline(
        out ComPtr<ID3D10Blob> vertexCode,
        out ComPtr<ID3D10Blob> geometryCode,
        out ComPtr<ID3D10Blob> hullCode,
        out ComPtr<ID3D10Blob> domainCode)
    {
        // Compile shaders.
        vertexCode = CompileShader("vs_5_0", VertexShaderSource);
        geometryCode = GeometryShaderSource != null ? CompileShader("gs_5_0", GeometryShaderSource) : default;
        hullCode = HullShaderSource != null ? CompileShader("hs_5_0", HullShaderSource) : default;
        domainCode = DomainShaderSource != null ? CompileShader("ds_5_0", DomainShaderSource) : default;

        // Create vertex shader.
        ComPtr<ID3D11VertexShader> newVertexShader = default;
        SilkMarshal.ThrowHResult
        (
            device.CreateVertexShader
            (
                vertexCode.GetBufferPointer(),
                vertexCode.GetBufferSize(),
                ref Unsafe.NullRef<ID3D11ClassLinkage>(),
                ref newVertexShader
            )
        );
        vertexShader = newVertexShader;

        // Create hull shader.
        if (hullCode.Handle != null)
        {
            ComPtr<ID3D11HullShader> newHullShader = default;
            SilkMarshal.ThrowHResult
            (
                device.CreateHullShader
                (
                    hullCode.GetBufferPointer(),
                    hullCode.GetBufferSize(),
                    ref Unsafe.NullRef<ID3D11ClassLinkage>(),
                    ref newHullShader
                )
            );
            hullShader = newHullShader;
        }

        // Create domain shader.
        if (domainCode.Handle != null)
        {
            ComPtr<ID3D11DomainShader> newDomainShader = default;
            SilkMarshal.ThrowHResult
            (
                device.CreateDomainShader
                (
                    domainCode.GetBufferPointer(),
                    domainCode.GetBufferSize(),
                    ref Unsafe.NullRef<ID3D11ClassLinkage>(),
                    ref newDomainShader
                )
            );
            domainShader = newDomainShader;
        }
    }

    private unsafe void SetupInputAssemblerState(ComPtr<ID3D10Blob> vertexCode)
    {
        fixed (byte* pos = SilkMarshal.StringToMemory("POSITION"))
        fixed (byte* texcoord = SilkMarshal.StringToMemory("TEXCOORD"))
        {
            var inputElements = new List<InputElementDesc>
            {
                new()
                {
                    SemanticName = pos,
                    SemanticIndex = 0,
                    Format = Format.FormatR32G32B32Float,
                    InputSlot = 0,
                    AlignedByteOffset = 0,
                    InputSlotClass = InputClassification.PerVertexData,
                    InstanceDataStepRate = 0
                },
                new()
                {
                    SemanticName = texcoord,
                    SemanticIndex = 0, // TEXCOORD0
                    Format = Format.FormatR32G32Float,
                    InputSlot = 0,
                    AlignedByteOffset = uint.MaxValue, // AUTO
                    InputSlotClass = InputClassification.PerVertexData,
                    InstanceDataStepRate = 0
                }
            };

            // Keep in memory (even if GC) until call to CreateInputLayout
            var streamSemanticNamesMemory = new List<GlobalMemory>();

            // Start at input slot 1 (0 is standard vertex data)
            uint inputSlot = 1;
            BufferDesc bufferDesc;
            foreach (var parameter in Parameters)
            {
                if (parameter.Key.StartsWith("stream."))
                {
                    var streamSemanticName = parameter.Key.Substring("stream.".Length);

                    var streamSemanticNameMemory = SilkMarshal.StringToMemory(streamSemanticName);
                    streamSemanticNamesMemory.Add(streamSemanticNameMemory);

                    inputElements.Add(new InputElementDesc
                    {
                        SemanticName = (byte*)streamSemanticNameMemory,
                        SemanticIndex = 0,
                        Format = Format.FormatR32G32B32A32Float,
                        InputSlot = inputSlot,
                        AlignedByteOffset = 0,
                        InputSlotClass = InputClassification.PerInstanceData,
                        InstanceDataStepRate = 0,
                    });

                    // Also create the vertex and bind it right away
                    var floatValues = parameter.Value.TrimStart('(').TrimEnd(')').Split(' ', StringSplitOptions.TrimEntries).Select(x => float.Parse(x, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
                    bufferDesc = new BufferDesc
                    {
                        ByteWidth = (uint)(sizeof(float) * floatValues.Length), // up to 4 floats
                        Usage = Usage.Default,
                        BindFlags = (uint)BindFlag.VertexBuffer,
                    };

                    ComPtr<ID3D11Buffer> vertexBufferForStream = default;
                    fixed (float* floatValuesPtr = floatValues)
                    {
                        var subresourceData = new SubresourceData
                        {
                            PSysMem = floatValuesPtr
                        };

                        SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, in subresourceData, ref vertexBufferForStream));
                    }

                    deviceContext.IASetVertexBuffers(inputSlot, 1, vertexBufferForStream, 0, 0);
                    inputSlot++;
                }
            }

            ComPtr<ID3D11InputLayout> newInputLayout = default;
            fixed (InputElementDesc* inputElementsPtr = inputElements.AsSpan())
                SilkMarshal.ThrowHResult
                (
                    device.CreateInputLayout
                    (
                        inputElementsPtr,
                        (uint)inputElements.Count,
                        vertexCode.GetBufferPointer(),
                        vertexCode.GetBufferSize(),
                        ref newInputLayout
                    )
                );
            inputLayout = newInputLayout;
        }

        // Update the input assembler to use our shader input layout, and associated vertex & index buffers.
        var topology = hullShader.Handle != null
            ? D3DPrimitiveTopology.D3DPrimitiveTopology3ControlPointPatchlist
            : D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist;
        deviceContext.IASetPrimitiveTopology(topology);
        deviceContext.IASetInputLayout(inputLayout);
        deviceContext.IASetVertexBuffers(0, 1, vertexBuffer, 3 * sizeof(float) + 2 * sizeof(float), 0);
        deviceContext.IASetIndexBuffer(indexBuffer, Format.FormatR32Uint, 0);

        // Bind base shaders.
        deviceContext.VSSetShader(vertexShader, ref Unsafe.NullRef<ComPtr<ID3D11ClassInstance>>(), 0);
        if (hullShader.Handle != null)
            deviceContext.HSSetShader(hullShader, ref Unsafe.NullRef<ComPtr<ID3D11ClassInstance>>(), 0);
        if (domainShader.Handle != null)
            deviceContext.DSSetShader(domainShader, ref Unsafe.NullRef<ComPtr<ID3D11ClassInstance>>(), 0);
    }

    public override unsafe void RenderFrame(Span<byte> result)
    {
        CompileAndSetupPipeline(out var vertexCode, out var geometryCode, out var hullCode, out var domainCode);

        // Create geometry shader.
        if (geometryCode.Handle != null)
        {
            ComPtr<ID3D11GeometryShader> newGeometryShader = default;
            SilkMarshal.ThrowHResult
            (
                device.CreateGeometryShader
                (
                    geometryCode.GetBufferPointer(),
                    geometryCode.GetBufferSize(),
                    ref Unsafe.NullRef<ID3D11ClassLinkage>(),
                    ref newGeometryShader
                )
            );
            geometryShader = newGeometryShader;
        }

        // Create pixel shader.
        ComPtr<ID3D10Blob> pixelCode = CompileShader("ps_5_0", PixelShaderSource);
        ComPtr<ID3D11PixelShader> newPixelShader = default;
        SilkMarshal.ThrowHResult
        (
            device.CreatePixelShader
            (
                pixelCode.GetBufferPointer(),
                pixelCode.GetBufferSize(),
                ref Unsafe.NullRef<ID3D11ClassLinkage>(),
                ref newPixelShader
            )
        );
        pixelShader = newPixelShader;

        SetupInputAssemblerState(vertexCode);

        // Bind GS and PS.
        if (geometryShader.Handle != null)
            deviceContext.GSSetShader(geometryShader, ref Unsafe.NullRef<ComPtr<ID3D11ClassInstance>>(), 0);
        deviceContext.PSSetShader(pixelShader, ref Unsafe.NullRef<ComPtr<ID3D11ClassInstance>>(), 0);

        ComPtr<ID3D11Texture2D> renderTexture = default;
        ComPtr<ID3D11Texture2D> renderTextureStaging = default;

        var textureDesc = new Texture2DDesc
        {
            Width = width,
            Height = height,
            Format = Format.FormatR8G8B8A8Unorm,
            MipLevels = 1,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.RenderTarget),
            Usage = Usage.Default,
            CPUAccessFlags = 0,
            MiscFlags = (uint)ResourceMiscFlag.None,
            SampleDesc = new SampleDesc(1, 0),
            ArraySize = 1
        };

        SilkMarshal.ThrowHResult
        (
            device.CreateTexture2D
            (
                in textureDesc,
                default,
                ref renderTexture
            )
        );

        textureDesc.BindFlags = 0;
        textureDesc.Usage = Usage.Staging;
        textureDesc.CPUAccessFlags = (uint)CpuAccessFlag.Read;

        SilkMarshal.ThrowHResult
        (
            device.CreateTexture2D
            (
                in textureDesc,
                default,
                ref renderTextureStaging
            )
        );

        // Create a view over the render target.
        ComPtr<ID3D11RenderTargetView> renderTargetView = default;
        SilkMarshal.ThrowHResult(device.CreateRenderTargetView(renderTexture, null, ref renderTargetView));

        // Clear the render target to be all black ahead of rendering.
        var backgroundColour = new[] { 0.0f, 0.0f, 0.0f, 1.0f };
        deviceContext.ClearRenderTargetView(renderTargetView, ref backgroundColour[0]);

        // Update the rasterizer state with the current viewport.
        var viewport = new Viewport(0, 0, width, height, 0, 1);
        deviceContext.RSSetViewports(1, in viewport);
        deviceContext.OMSetRenderTargets(1, ref renderTargetView, ref Unsafe.NullRef<ID3D11DepthStencilView>());

        ApplyParameters();

        // Draw the quad.
        deviceContext.DrawIndexed(6, 0, 0);

        deviceContext.CopyResource(renderTextureStaging, renderTexture);

        MappedSubresource mappedResource = default;
        deviceContext.Map(renderTextureStaging, 0, Map.MapRead, 0, ref mappedResource);
        var span = new Span<byte>(mappedResource.PData, (int)(width * height * 4));
        span.CopyTo(result);
        deviceContext.Unmap(renderTextureStaging, 0);

        // Still do a copy to backbuffer and present, for debugging purpose (i.e. if we run RenderDoc or such debug tools)
        var framebuffer = swapchain.GetBuffer<ID3D11Texture2D>(0);

        deviceContext.CopySubresourceRegion(framebuffer, 0, 0, 0, 0, renderTexture, 0, null);

        renderTextureStaging.Dispose();
        renderTexture.Dispose();

        renderTargetView.Dispose();

        framebuffer.Dispose();

        vertexCode.Dispose();
        if (geometryCode.Handle != null) geometryCode.Dispose();
        if (hullCode.Handle != null) hullCode.Dispose();
        if (domainCode.Handle != null) domainCode.Dispose();
        pixelCode.Dispose();
    }

    public unsafe void RenderFrameWithStreamOutput(out byte[] soData, out int soVertexCount)
    {
        CompileAndSetupPipeline(out var vertexCode, out var geometryCode, out var hullCode, out var domainCode);

        // Determine which bytecode to use for SO declarations: GS if present, else DS, else VS
        ComPtr<ID3D10Blob> soStageCode = geometryCode.Handle != null ? geometryCode
            : domainCode.Handle != null ? domainCode
            : vertexCode;

        // Reflect on the SO stage to get output parameter descriptions
        ComPtr<ID3D11ShaderReflection> soReflection = default;
        SilkMarshal.ThrowHResult(
            compiler.Reflect(
                soStageCode.GetBufferPointer(),
                soStageCode.GetBufferSize(),
                out soReflection
            )
        );

        ShaderDesc soShaderDesc = default;
        soReflection.GetDesc(ref soShaderDesc);

        var soEntries = new List<SODeclarationEntry>();
        var semanticNameMemories = new List<GlobalMemory>();
        uint soStride = 0;

        for (uint i = 0; i < soShaderDesc.OutputParameters; i++)
        {
            SignatureParameterDesc paramDesc = default;
            soReflection.GetOutputParameterDesc(i, ref paramDesc);

            var semanticName = SilkMarshal.PtrToString((nint)paramDesc.SemanticName);
            // Skip system-value semantics like SV_Position
            if (semanticName.StartsWith("SV_", StringComparison.OrdinalIgnoreCase))
                continue;

            // Count the number of components used from the mask
            byte componentCount = 0;
            var mask = paramDesc.Mask;
            while (mask != 0) { componentCount += (byte)(mask & 1); mask >>= 1; }

            var nameMemory = SilkMarshal.StringToMemory(semanticName);
            semanticNameMemories.Add(nameMemory);

            soEntries.Add(new SODeclarationEntry
            {
                Stream = (uint)paramDesc.Stream,
                SemanticName = (byte*)nameMemory,
                SemanticIndex = (uint)paramDesc.SemanticIndex,
                StartComponent = 0,
                ComponentCount = componentCount,
                OutputSlot = 0
            });

            soStride += (uint)(componentCount * sizeof(float));
        }

        soReflection.Dispose();

        // Create GS with stream output (no rasterization)
        ComPtr<ID3D11GeometryShader> soGeometryShader = default;
        fixed (SODeclarationEntry* soEntriesPtr = soEntries.ToArray())
        {
            SilkMarshal.ThrowHResult(
                device.CreateGeometryShaderWithStreamOutput(
                    soStageCode.GetBufferPointer(),
                    soStageCode.GetBufferSize(),
                    in soEntriesPtr[0],
                    (uint)soEntries.Count,
                    in soStride,
                    1,
                    unchecked((uint)(-1)), // D3D11_SO_NO_RASTERIZED_STREAM
                    ref Unsafe.NullRef<ID3D11ClassLinkage>(),
                    ref soGeometryShader
                )
            );
        }

        // Create SO output buffer (max 64KB)
        const uint soBufferSize = 64 * 1024;
        ComPtr<ID3D11Buffer> soBuffer = default;
        var bufferDesc = new BufferDesc
        {
            ByteWidth = soBufferSize,
            Usage = Usage.Default,
            BindFlags = (uint)BindFlag.StreamOutput,
        };
        SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, null, ref soBuffer));

        // Create staging buffer for readback
        ComPtr<ID3D11Buffer> soStagingBuffer = default;
        bufferDesc = new BufferDesc
        {
            ByteWidth = soBufferSize,
            Usage = Usage.Staging,
            CPUAccessFlags = (uint)CpuAccessFlag.Read,
        };
        SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, null, ref soStagingBuffer));

        // Create SO statistics query
        ComPtr<ID3D11Query> soStatsQuery = default;
        var queryDesc = new QueryDesc { Query = Query.SOStatistics };
        SilkMarshal.ThrowHResult(device.CreateQuery(in queryDesc, ref soStatsQuery));

        SetupInputAssemblerState(vertexCode);

        // Bind SO GS (no pixel shader for SO-only rendering)
        deviceContext.GSSetShader(soGeometryShader, ref Unsafe.NullRef<ComPtr<ID3D11ClassInstance>>(), 0);

        ApplyParameters();

        // Bind SO target
        uint soOffset = 0;
        deviceContext.SOSetTargets(1, soBuffer, in soOffset);

        // Begin query, draw, end query
        deviceContext.Begin(soStatsQuery);
        deviceContext.DrawIndexed(3, 0, 0);
        deviceContext.End(soStatsQuery);

        // Wait for query results
        QueryDataSOStatistics soStats = default;
        while (deviceContext.GetData(soStatsQuery, ref soStats, (uint)sizeof(QueryDataSOStatistics), 0) != 0)
        {
            // Spin until data is ready
        }

        // Read back SO buffer
        deviceContext.CopyResource(soStagingBuffer, soBuffer);
        MappedSubresource mappedResource = default;
        deviceContext.Map(soStagingBuffer, 0, Map.MapRead, 0, ref mappedResource);

        // NumPrimitivesWritten is based on the output topology:
        // - PointStream: each Append = 1 point = 1 primitive
        // - TriangleStream/tessellation: each triangle = 1 primitive
        soVertexCount = (int)soStats.NumPrimitivesWritten;

        soData = new byte[soBufferSize];
        new Span<byte>(mappedResource.PData, (int)soBufferSize).CopyTo(soData);
        deviceContext.Unmap(soStagingBuffer, 0);

        // Copy to backbuffer for debug tools
        var framebuffer = swapchain.GetBuffer<ID3D11Texture2D>(0);
        framebuffer.Dispose();

        // Cleanup
        soStatsQuery.Dispose();
        soStagingBuffer.Dispose();
        soBuffer.Dispose();
        soGeometryShader.Dispose();
        vertexCode.Dispose();
        if (geometryCode.Handle != null) geometryCode.Dispose();
        if (hullCode.Handle != null) hullCode.Dispose();
        if (domainCode.Handle != null) domainCode.Dispose();
    }

    private unsafe void ApplyParameters(bool compute = false)
    {
        BufferDesc bufferDesc;
        // UAVs share the render targets' slots in a pixel shader, and the output merger's UAVs are set together:
        // a second OMSetRenderTargetsAndUnorderedAccessViews call unbinds the UAV of the first, so they are bound after the loop.
        var outputMergerUavs = new List<(int Slot, ComPtr<ID3D11UnorderedAccessView> View)>();
        foreach (var (resourceReflection, resourceType, value) in MatchResourceParameters())
        {
            if (resourceType == "cbuffer")
            {
                var cbufferData = BuildCBufferData(resourceReflection.RawName, value);

                ComPtr<ID3D11Buffer> cbuffer = default;
                bufferDesc = new BufferDesc
                {
                    ByteWidth = (uint)cbufferData.Length,
                    Usage = Usage.Default,
                    BindFlags = (uint)BindFlag.ConstantBuffer,
                };

                fixed (byte* cbufferDataPtr = cbufferData)
                {
                    var subresourceData = new SubresourceData
                    {
                        PSysMem = cbufferDataPtr
                    };

                    SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, in subresourceData, ref cbuffer));
                }
                deviceContext.CSSetConstantBuffers((uint)resourceReflection.SlotStart, 1U, &cbuffer.Handle);
                deviceContext.VSSetConstantBuffers((uint)resourceReflection.SlotStart, 1U, &cbuffer.Handle);
                deviceContext.HSSetConstantBuffers((uint)resourceReflection.SlotStart, 1U, &cbuffer.Handle);
                deviceContext.DSSetConstantBuffers((uint)resourceReflection.SlotStart, 1U, &cbuffer.Handle);
                deviceContext.GSSetConstantBuffers((uint)resourceReflection.SlotStart, 1U, &cbuffer.Handle);
                deviceContext.PSSetConstantBuffers((uint)resourceReflection.SlotStart, 1U, &cbuffer.Handle);
            }
            else if (resourceType == "buffer")
            {
                var color = ParseColor(value);

                ComPtr<ID3D11Buffer> buffer = default;
                bufferDesc = new BufferDesc
                {
                    ByteWidth = sizeof(uint),
                    Usage = Usage.Default,
                    BindFlags = (uint)BindFlag.ShaderResource,
                    StructureByteStride = sizeof(uint),
                };

                {
                    var subresourceData = new SubresourceData
                    {
                        PSysMem = (byte*)&color,
                    };

                    SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, in subresourceData, ref buffer));
                }

                // Create a view of the texture for the shader.
                ComPtr<ID3D11ShaderResourceView> bufferSRV = default;
                var srvDesc = new ShaderResourceViewDesc
                {
                    Format = Format.FormatR8G8B8A8Unorm,
                    ViewDimension = D3DSrvDimension.D3DSrvDimensionBuffer,
                    Anonymous = new ShaderResourceViewDescUnion
                    {
                        Buffer = new()
                        {
                            NumElements = 1,
                            FirstElement = 0,
                        }
                    },
                };

                SilkMarshal.ThrowHResult
                (
                    device.CreateShaderResourceView
                    (
                        buffer,
                        in srvDesc,
                        ref bufferSRV
                    )
                );

                deviceContext.CSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
                deviceContext.VSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
                deviceContext.HSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
                deviceContext.DSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
                deviceContext.GSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
                deviceContext.PSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
            }
            else if (resourceType == "structuredbuffer")
            {
                var (stride, data) = ParseStructuredBufferData(value);
                // Byte address buffers are raw views of 4-byte words; read-write buffers are UAVs
                var raw = resourceReflection.Type is EffectParameterType.ByteAddressBuffer or EffectParameterType.RWByteAddressBuffer;
                var unorderedAccess = resourceReflection.Class == EffectParameterClass.UnorderedAccessView;
                var elementCount = (uint)(data.Length / (raw ? sizeof(uint) : stride));

                ComPtr<ID3D11Buffer> buffer = default;
                bufferDesc = new BufferDesc
                {
                    ByteWidth = (uint)data.Length,
                    Usage = Usage.Default,
                    BindFlags = (uint)(unorderedAccess ? BindFlag.UnorderedAccess | BindFlag.ShaderResource : BindFlag.ShaderResource),
                    MiscFlags = (uint)(raw ? ResourceMiscFlag.BufferAllowRawViews : ResourceMiscFlag.BufferStructured),
                    StructureByteStride = raw ? 0 : (uint)stride,
                };
                fixed (byte* dataPtr = data)
                {
                    var subresourceData = new SubresourceData { PSysMem = dataPtr };
                    SilkMarshal.ThrowHResult(device.CreateBuffer(in bufferDesc, in subresourceData, ref buffer));
                }
                structuredBuffers[resourceReflection.KeyInfo.KeyName] = buffer;

                if (unorderedAccess)
                {
                    ComPtr<ID3D11UnorderedAccessView> bufferUAV = default;
                    var uavDesc = new UnorderedAccessViewDesc
                    {
                        Format = raw ? Format.FormatR32Typeless : Format.FormatUnknown,
                        ViewDimension = UavDimension.Buffer,
                        Anonymous = new UnorderedAccessViewDescUnion { Buffer = new() { FirstElement = 0, NumElements = elementCount, Flags = raw ? (uint)BufferUavFlag.Raw : 0 } },
                    };
                    SilkMarshal.ThrowHResult(device.CreateUnorderedAccessView(buffer, in uavDesc, ref bufferUAV));

                    // A UAV bound to the output merger is unbound from the compute stage, so only one of them.
                    if (compute)
                        deviceContext.CSSetUnorderedAccessViews((uint)resourceReflection.SlotStart, 1U, &bufferUAV.Handle, (uint*)null);
                    else
                        outputMergerUavs.Add((resourceReflection.SlotStart, bufferUAV));
                }
                else
                {
                    ComPtr<ID3D11ShaderResourceView> bufferSRV = default;
                    var srvDesc = new ShaderResourceViewDesc
                    {
                        Format = raw ? Format.FormatR32Typeless : Format.FormatUnknown,
                        ViewDimension = D3DSrvDimension.D3D11SrvDimensionBufferex,
                        Anonymous = new ShaderResourceViewDescUnion { BufferEx = new() { FirstElement = 0, NumElements = elementCount, Flags = raw ? (uint)BufferexSrvFlag.Raw : 0 } },
                    };
                    SilkMarshal.ThrowHResult(device.CreateShaderResourceView(buffer, in srvDesc, ref bufferSRV));

                    deviceContext.CSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
                    deviceContext.VSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
                    deviceContext.PSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &bufferSRV.Handle);
                }
            }
            else if (resourceType == "texture")
            {
                var color = ParseColor(value);

                var textureDesc = new Texture2DDesc
                {
                    Width = 1,
                    Height = 1,
                    Format = Format.FormatR8G8B8A8Unorm,
                    MipLevels = 1,
                    BindFlags = (uint)BindFlag.ShaderResource,
                    Usage = Usage.Default,
                    CPUAccessFlags = 0,
                    MiscFlags = (uint)ResourceMiscFlag.None,
                    SampleDesc = new SampleDesc(1, 0),
                    ArraySize = 1
                };

                var subresourceData = new SubresourceData
                {
                    PSysMem = &color,
                    SysMemPitch = sizeof(int) * 1,
                    SysMemSlicePitch = sizeof(int) * 1 * 1,
                };

                ComPtr<ID3D11Texture2D> texture = default;
                SilkMarshal.ThrowHResult
                (
                    device.CreateTexture2D
                    (
                        in textureDesc,
                        in subresourceData,
                        ref texture
                    )
                );

                // Create a view of the texture for the shader.
                ComPtr<ID3D11ShaderResourceView> textureSRV = default;
                var srvDesc = new ShaderResourceViewDesc
                {
                    Format = Format.FormatR8G8B8A8Unorm,
                    ViewDimension = D3DSrvDimension.D3DSrvDimensionTexture2D,
                    Anonymous = new ShaderResourceViewDescUnion
                    {
                        Texture2D = new()
                        {
                            MipLevels = 1,
                            MostDetailedMip = 0,
                        }
                    },
                };

                SilkMarshal.ThrowHResult
                (
                    device.CreateShaderResourceView
                    (
                        texture,
                        in srvDesc,
                        ref textureSRV
                    )
                );

                deviceContext.CSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &textureSRV.Handle);
                deviceContext.VSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &textureSRV.Handle);
                deviceContext.HSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &textureSRV.Handle);
                deviceContext.DSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &textureSRV.Handle);
                deviceContext.GSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &textureSRV.Handle);
                deviceContext.PSSetShaderResources((uint)resourceReflection.SlotStart, 1U, &textureSRV.Handle);
            }
        }

        if (outputMergerUavs.Count > 0)
        {
            // Keep the bound render target; slots between the UAVs stay empty.
            const uint keepRenderTargetsAndDepthStencil = 0xFFFFFFFF;
            var startSlot = outputMergerUavs.Min(x => x.Slot);
            var views = new nint[outputMergerUavs.Max(x => x.Slot) - startSlot + 1];
            foreach (var (slot, view) in outputMergerUavs)
                views[slot - startSlot] = (nint)view.Handle;
            fixed (nint* viewsPtr = views)
                deviceContext.OMSetRenderTargetsAndUnorderedAccessViews(keepRenderTargetsAndDepthStencil, (ID3D11RenderTargetView**)null, (ID3D11DepthStencilView*)null, (uint)startSlot, (uint)views.Length, (ID3D11UnorderedAccessView**)viewsPtr, (uint*)null);
        }
    }
}
