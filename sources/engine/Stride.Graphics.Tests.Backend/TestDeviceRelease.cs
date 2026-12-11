// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11

using Silk.NET.Direct3D11;
using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Direct3D 11, disposing a Graphics Device releases the native device and its immediate context.
/// </summary>
public class TestDeviceRelease
{
    [Fact]
    public void DisposeReleasesDeviceAndImmediateContext()
    {
        var device = GraphicsDevice.New();
        var nativeDevice = GraphicsMarshal.GetNativeDevice(device);
        var nativeContext = GraphicsMarshal.GetNativeDeviceContext(device);
        nativeDevice.AddRef();
        nativeContext.AddRef();

        device.Dispose();

        // Each Release returns the references others still hold. The context first: it holds a reference on its device.
        Assert.Equal(0u, nativeContext.Release());
        Assert.Equal(0u, nativeDevice.Release());
    }
}

#endif
