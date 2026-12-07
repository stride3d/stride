// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11

using System;
using System.Runtime.InteropServices;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Stride.Graphics.Tests;

/// <summary>
///   Makes the immediate context of a Direct3D 11 device wait for a fence that only the test signals: what is recorded
///   after runs on the GPU only once <see cref="Release"/> is called.
/// </summary>
/// <remarks>
///   Direct3D 11 can't signal a fence from the CPU: a second device on the same adapter opens the shared fence and
///   signals it from its own context.
/// </remarks>
internal sealed unsafe class ContextBlocker : IDisposable
{
    private ComPtr<ID3D11Fence> fence;
    private ComPtr<ID3D11Device> otherDevice;
    private ComPtr<ID3D11DeviceContext4> otherContext;
    private ComPtr<ID3D11Fence> otherFence;

    public ContextBlocker(GraphicsDevice device)
    {
        var nativeDevice = device.NativeDevice;
        Check(nativeDevice.QueryInterface(out ComPtr<ID3D11Device5> device5));
        Check(device5.CreateFence(InitialValue: 0, FenceFlag.Shared, out fence));
        device5.Dispose();

        void* sharedHandle = null;
        Check(fence.CreateSharedHandle((SecurityAttributes*) null, GenericAll, (char*) null, &sharedHandle));
        try
        {
            Check(nativeDevice.QueryInterface(out ComPtr<IDXGIDevice> dxgiDevice));
            ComPtr<IDXGIAdapter> adapter = default;
            Check(dxgiDevice.GetAdapter(ref adapter));
            dxgiDevice.Dispose();

            ComPtr<ID3D11DeviceContext> context = default;
            D3DFeatureLevel featureLevel = default;
            Check(D3D11.GetApi(window: null).CreateDevice(adapter, D3DDriverType.Unknown, Software: 0, Flags: 0, pFeatureLevels: null, FeatureLevels: 0,
                                                         D3D11.SdkVersion, ref otherDevice, ref featureLevel, ref context));
            adapter.Dispose();
            Check(context.QueryInterface(out otherContext));
            context.Dispose();

            Check(otherDevice.QueryInterface(out ComPtr<ID3D11Device5> otherDevice5));
            Check(otherDevice5.OpenSharedFence(sharedHandle, out otherFence));
            otherDevice5.Dispose();
        }
        finally
        {
            CloseHandle((nint) sharedHandle);
        }

        Check(device.NativeDeviceContext.QueryInterface(out ComPtr<ID3D11DeviceContext4> context4));
        Check(context4.Wait(fence, 1));
        context4.Dispose();
    }

    /// <summary>
    ///   Lets the immediate context run what was recorded on it.
    /// </summary>
    public void Release()
    {
        if (fence.GetCompletedValue() >= 1)
            return;
        Check(otherContext.Signal(otherFence, 1));
        otherContext.Flush();
    }

    public void Dispose()
    {
        Release();
        otherFence.Dispose();
        otherContext.Dispose();
        otherDevice.Dispose();
        fence.Dispose();
    }

    private const uint GenericAll = 0x10000000;

    private static void Check(HResult result)
    {
        if (result.IsFailure)
            result.Throw();
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
}

#endif
