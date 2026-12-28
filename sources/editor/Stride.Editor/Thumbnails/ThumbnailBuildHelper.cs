// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable
using System;
using System.Threading;
using Stride.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Editor.Resources;
using Stride.Graphics;
using System.Numerics;

namespace Stride.Editor.Thumbnails
{
    /// This should be used for overlaying build status icon on top of thumbnail.
    public class ThumbnailBuildHelper : IDisposable
    {
        private static readonly object thumbnailLock = new object();
        private static GraphicsDevice staticGraphicsDevice;
        private static GraphicsContext staticGraphicsContext;
        private static SpriteBatch staticSpriteBatch;

        private static Texture staticRenderTarget;
        private static TextureReadback staticRenderTargetReadback;

        private static Texture errorTexture;
        private static Texture warningTexture;

        public GraphicsDevice GraphicsDevice;
        public GraphicsContext GraphicsContext;
        public SpriteBatch SpriteBatch;
        public Texture RenderTarget;

        bool lockWasTaken;

        public ThumbnailBuildHelper()
        {
            Monitor.Enter(thumbnailLock, ref lockWasTaken);

            // Initialize device
            InitializeDevice();
        }

        public void Dispose()
        {
            if (lockWasTaken)
                Monitor.Exit(thumbnailLock);
        }

        private void InitializeDevice()
        {
            // If first time, let's create graphics device and resources
            if (staticGraphicsDevice == null)
            {
                staticGraphicsDevice = GraphicsDevice.New(StrideConfig.GraphicsDebugMode ? DeviceCreationFlags.Debug : DeviceCreationFlags.None);
                // Shared like the device: a context owns a command list, which was created per use and never disposed
                staticGraphicsContext = new GraphicsContext(staticGraphicsDevice);
                staticSpriteBatch = new SpriteBatch(staticGraphicsDevice);
            }

            GraphicsDevice = staticGraphicsDevice;
            GraphicsContext = staticGraphicsContext;
            SpriteBatch = staticSpriteBatch;
        }

        public void InitializeRenderTargets(PixelFormat format, int width, int height)
        {
            // Create render target of appropriate size (we expect it to always be the same, otherwise this might need some improvement)
            if (staticRenderTarget == null || (staticRenderTarget.Width != width || staticRenderTarget.Height != height || staticRenderTarget.Format != format))
            {
                staticRenderTarget?.Dispose();
                staticRenderTarget = Texture.New2D(staticGraphicsDevice, width, height, format, TextureFlags.RenderTarget);
            }

            RenderTarget = staticRenderTarget;
        }

        /// <summary>
        /// Reads the render target back into CPU memory, row after row without padding.
        /// </summary>
        /// <param name="destination">Receives the texels of the render target.</param>
        public void ReadRenderTarget(Span<byte> destination)
        {
            staticRenderTargetReadback ??= new TextureReadback(GraphicsDevice);
            staticRenderTargetReadback.Copy(GraphicsContext.CommandList, RenderTarget);
            staticRenderTargetReadback.Wait(GraphicsContext.CommandList);
            staticRenderTargetReadback.TryGetData(destination);
        }

        /// <summary>
        /// Applies the build status on top of a thumbnail image (using overlay icons).
        /// </summary>
        /// <param name="thumbnailImage">The thumbnail image.</param>
        /// <param name="dependencyBuildStatus">The dependency build status.</param>
        public static unsafe void ApplyThumbnailStatus(Image thumbnailImage, LogMessageType dependencyBuildStatus)
        {
            // No warning or error, nothing to do (or maybe we should display a logo for "info"?)
            if (dependencyBuildStatus < LogMessageType.Warning)
                return;

            using (var thumbnailBuilderHelper = new ThumbnailBuildHelper())
            {
                if (errorTexture == null)
                {
                    // Load status textures
                    errorTexture = TextureExtensions.FromFileData(thumbnailBuilderHelper.GraphicsDevice, DefaultThumbnails.ThumbnailDependencyError);
                    warningTexture = TextureExtensions.FromFileData(thumbnailBuilderHelper.GraphicsDevice, DefaultThumbnails.ThumbnailDependencyWarning);
                }

                var texture = dependencyBuildStatus == LogMessageType.Warning ? warningTexture : errorTexture;
                using (var thumbnailTexture = Texture.New(thumbnailBuilderHelper.GraphicsDevice, thumbnailImage))
                {
                    thumbnailBuilderHelper.CombineTextures(thumbnailTexture, texture, thumbnailImage.Description.Width - texture.Width - 4, thumbnailImage.Description.Height - texture.Height - 4);
                }

                // Read back result to image
                thumbnailBuilderHelper.ReadRenderTarget(new Span<byte>((void*)thumbnailImage.PixelBuffer[0].DataPointer, thumbnailImage.PixelBuffer[0].BufferStride));
                thumbnailImage.Description.Format = thumbnailBuilderHelper.RenderTarget.Format; // In case channels are swapped
            }
        }

        public unsafe void Combine(Texture texture, Image image)
        {
            lock (thumbnailLock)
            {
                using (var texture2 = Texture.New(GraphicsDevice, image))
                {
                    CombineTextures(texture, texture2, 0, 0);
                }

                // Read back result to image
                ReadRenderTarget(new Span<byte>((void*)image.PixelBuffer[0].DataPointer, image.PixelBuffer[0].BufferStride));
                image.Description.Format = RenderTarget.Format; // In case channels are swapped
            }
        }

        private void CombineTextures(Texture texture1, Texture texture2, int positionX, int positionY)
        {
            InitializeRenderTargets(PixelFormat.R8G8B8A8_UNorm, texture1.Description.Width, texture1.Description.Height);

            // A frame: without End() the device never releases what a frame leaves behind
            GraphicsDevice.Begin();
            try
            {
                GraphicsContext.ResourceGroupAllocator.Reset(GraphicsContext.CommandList);

                // Generate thumbnail with status icon
                // Clear (transparent)
                GraphicsContext.CommandList.Clear(RenderTarget, new Color4());
                GraphicsContext.CommandList.SetRenderTargetAndViewport(null, staticRenderTarget);

                // Render thumbnail and status sprite
                SpriteBatch.Begin(GraphicsContext);
                SpriteBatch.Draw(texture1, Vector2.Zero);
                SpriteBatch.Draw(texture2, new Vector2(positionX, positionY));
                SpriteBatch.End();
            }
            finally
            {
                GraphicsDevice.End();
            }
        }
    }
}
