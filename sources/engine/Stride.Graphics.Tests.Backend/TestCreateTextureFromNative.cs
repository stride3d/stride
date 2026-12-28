// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12
using System.Linq;
using Xunit;
#if STRIDE_GRAPHICS_API_DIRECT3D11
using NativeTexture = Silk.NET.Direct3D11.ID3D11Texture2D;
#else
using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;
using Stride.Core.Mathematics;
using Stride.Rendering;
using NativeTexture = Silk.NET.Direct3D12.ID3D12Resource;
#endif

namespace Stride.Graphics.Tests;

public unsafe class TestCreateTextureFromNative : BackendTestGameBase
{
    /// <summary>
    /// A Texture made from a native texture holds one reference to it: the caller's with <c>takeOwnership</c>, one of its
    /// own without.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTextureHoldsOneReference(bool takeOwnership)
    {
        PerformTest(game =>
        {
            using var source = Texture.New2D(game.GraphicsDevice, 4, 4, PixelFormat.R8G8B8A8_UNorm);
            var native = (NativeTexture*)source.NativeResource.Handle;
            var referenceCount = GetReferenceCount(native);

            // The reference the caller gives to the Texture
            if (takeOwnership)
                native->AddRef();

            using var texture = GraphicsMarshal.CreateTextureFromNative(game.GraphicsDevice, native, takeOwnership);

            Assert.Equal(referenceCount + 1, GetReferenceCount(native));
        });
    }

#if STRIDE_GRAPHICS_API_DIRECT3D12
    /// <summary>
    /// Shaders read a wrapped texture, also one with simultaneous access, which never leaves the common layout.
    /// </summary>
    [Theory]
    [InlineData(ResourceFlags.None)]
    [InlineData(ResourceFlags.AllowSimultaneousAccess)]
    public void ShadersReadTheTexture(ResourceFlags flags)
    {
        PerformTest(game =>
        {
            const int Size = 4;
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;

            var heap = new HeapProperties { Type = HeapType.Default };
            var description = new ResourceDesc
            {
                Dimension = ResourceDimension.Texture2D,
                Width = Size, Height = Size, DepthOrArraySize = 1, MipLevels = 1,
                Format = Format.FormatR8G8B8A8Unorm,
                SampleDesc = new SampleDesc(1, 0),
                Flags = flags,
            };
            SilkMarshal.ThrowHResult(device.NativeDevice.CreateCommittedResource(in heap, HeapFlags.None, in description, ResourceStates.Common, null, out ComPtr<ID3D12Resource> native));

            using var texture = GraphicsMarshal.CreateTextureFromNative(device, native, takeOwnership: true);
            var pixels = Enumerable.Repeat(new Color(10, 20, 30, 255), Size * Size).ToArray();
            texture.SetData(commandList, pixels);

            using var target = Texture.New2D(device, Size, Size, PixelFormat.R8G8B8A8_UNorm, TextureFlags.RenderTarget);
            commandList.ResourceBarrierTransition(texture, BarrierLayout.ShaderResource);
            commandList.ResourceBarrierTransition(target, BarrierLayout.RenderTarget);
            commandList.SetRenderTargetAndViewport(null, target);
            game.GraphicsContext.DrawTexture(texture);

            Assert.Equal(pixels, target.ReadBack<Color>(commandList).Wait());
        });
    }
#endif

    private static uint GetReferenceCount(NativeTexture* native)
    {
        native->AddRef();
        return native->Release();
    }
}
#endif
