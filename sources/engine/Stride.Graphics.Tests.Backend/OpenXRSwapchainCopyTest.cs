// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12
using System.Threading.Tasks;
using Xunit;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.VirtualReality;
#if STRIDE_GRAPHICS_API_DIRECT3D12
using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;
#endif

namespace Stride.Graphics.Tests
{
    /// <summary>
    /// Checks that the frame rendered for the headset reaches the OpenXR swapchain image. A swapchain image is created by
    /// the OpenXR runtime, so a texture stands in for it, and the screenshot shows what the headset would show.
    /// On Direct3D12, it is a typeless resource in the render target state, as runtimes create them.
    /// </summary>
    public class OpenXRSwapchainCopyTest : GameTestBase
    {
        private const int Size = 256;

        private Texture pattern;
        private Texture renderFrame;
#if STRIDE_GRAPHICS_API_DIRECT3D11
        private Texture swapchainImage;
#else
        // A native resource Stride doesn't track: it is shown through a copy
        private ComPtr<ID3D12Resource> swapchainImage;
        private Texture shownImage;
#endif

        protected override async Task LoadContent()
        {
            await base.LoadContent();

            // Four colored quarters, so a flipped or partial copy shows too
            var pixels = new Color[Size * Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                    pixels[y * Size + x] = (x < Size / 2, y < Size / 2) switch
                    {
                        (true, true) => Color.Red,
                        (false, true) => Color.Lime,
                        (true, false) => Color.Blue,
                        _ => Color.White,
                    };
            }
            pattern = Texture.New2D(GraphicsDevice, Size, Size, PixelFormat.R8G8B8A8_UNorm, pixels).DisposeBy(this);

            var flags = TextureFlags.ShaderResource | TextureFlags.RenderTarget;
            renderFrame = Texture.New2D(GraphicsDevice, Size, Size, PixelFormat.R8G8B8A8_UNorm, flags).DisposeBy(this);
#if STRIDE_GRAPHICS_API_DIRECT3D11
            swapchainImage = Texture.New2D(GraphicsDevice, Size, Size, PixelFormat.R8G8B8A8_UNorm, flags).DisposeBy(this);
#else
            swapchainImage = CreateRuntimeSwapchainImage();
            shownImage = Texture.New2D(GraphicsDevice, Size, Size, PixelFormat.R8G8B8A8_UNorm, flags).DisposeBy(this);
#endif
        }

#if STRIDE_GRAPHICS_API_DIRECT3D12
        private unsafe ComPtr<ID3D12Resource> CreateRuntimeSwapchainImage()
        {
            var description = new ResourceDesc
            {
                Dimension = ResourceDimension.Texture2D,
                Width = Size,
                Height = Size,
                DepthOrArraySize = 1,
                MipLevels = 1,
                Format = Format.FormatR8G8B8A8Typeless,
                SampleDesc = new SampleDesc(1, 0),
                Flags = ResourceFlags.AllowRenderTarget,
            };
            var heap = new HeapProperties { Type = HeapType.Default };

            // A new committed resource is filled with zeros: black where the copy writes nothing
            HResult result = GraphicsDevice.NativeDevice.CreateCommittedResource(in heap, HeapFlags.None, in description, ResourceStates.RenderTarget,
                                                                               pOptimizedClearValue: null, out ComPtr<ID3D12Resource> image);
            result.Throw();
            return image;
        }

        protected override void UnloadContent()
        {
            // Released by the device with its own resources, once the GPU is done, and before it reports live objects
            GraphicsDevice.FrameTemporaryResources.Enqueue(GraphicsDevice.FrameFence.NextFenceValue, swapchainImage);
            base.UnloadContent();
        }
#endif

        protected override void RegisterTests()
        {
            base.RegisterTests();

            FrameGameSystem.Draw(DrawHeadsetFrame).TakeScreenshot();
        }

        private unsafe void DrawHeadsetFrame()
        {
            var commandList = GraphicsContext.CommandList;

#if STRIDE_GRAPHICS_API_DIRECT3D11
            // A swapchain image holds nothing the game drew
            commandList.Clear(swapchainImage, Color.Black);
#endif

            commandList.SetRenderTargetAndViewport(null, renderFrame);
            GraphicsContext.DrawTexture(pattern);

#if STRIDE_GRAPHICS_API_DIRECT3D11
            OpenXRHmd.CopyToSwapchainImage(commandList, renderFrame, swapchainImage.NativeResource.Handle);
            var shownImage = swapchainImage;
#else
            OpenXRHmd.CopyToSwapchainImage(commandList, renderFrame, swapchainImage.Handle);
            commandList.CopyFromExternalResource(swapchainImage.Handle, ResourceStates.RenderTarget, shownImage);
#endif

            commandList.Clear(GraphicsDevice.Presenter.BackBuffer, Color.Gray);
            commandList.Clear(GraphicsDevice.Presenter.DepthStencilBuffer, DepthStencilClearOptions.DepthBuffer | DepthStencilClearOptions.Stencil);
            commandList.SetRenderTargetAndViewport(GraphicsDevice.Presenter.DepthStencilBuffer, GraphicsDevice.Presenter.BackBuffer);
            GraphicsContext.DrawTexture(shownImage);
        }

        [Fact]
        public void RenderedFrameReachesTheSwapchainImage()
        {
            RunGameTest(new OpenXRSwapchainCopyTest());
        }
    }
}
#endif
