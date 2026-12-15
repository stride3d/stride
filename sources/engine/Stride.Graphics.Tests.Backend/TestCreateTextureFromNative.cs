// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12
using Xunit;
#if STRIDE_GRAPHICS_API_DIRECT3D11
using NativeTexture = Silk.NET.Direct3D11.ID3D11Texture2D;
#else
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

    private static uint GetReferenceCount(NativeTexture* native)
    {
        native->AddRef();
        return native->Release();
    }
}
#endif
