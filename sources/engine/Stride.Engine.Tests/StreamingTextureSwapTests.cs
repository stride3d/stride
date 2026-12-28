// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.InteropServices;
using System.Threading;

using Xunit;

using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Streaming;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Streaming;

namespace Stride.Engine.Tests;

/// <summary>
///   A streamed texture keeps its current mips until the upload of its new ones completed, then swaps them in.
/// </summary>
public class StreamingTextureSwapTests : GameTestBase
{
    private const int Width = 2048;
    private const int Height = 1024;
    private const int SliceCount = 4;

    public StreamingTextureSwapTests()
    {
        // Texture arrays
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
    }

    // The texture the streaming task would have created, set directly. Not registered with the manager, whose updates
    // would stream and swap it too, so not disposed either: it goes with the device
    private sealed class PendingStreamingTexture : StreamingTexture
    {
        public PendingStreamingTexture(Game game, Texture texture) : base(game.Streaming, texture)
        {
            // A storage without chunks: the swap names the texture after it
            var header = new ContentStorageHeader { DataUrl = nameof(StreamingTextureSwapTests), Chunks = [] };
            Init(game.Services.GetService<IDatabaseFileProviderService>(), game.Streaming.ContentStreaming.GetStorage(ref header));
        }

        public void SetPending(Texture newTexture) => textureToSync = newTexture;
    }

    [Fact]
    public void AStreamedTextureIsSwappedOnlyOnceItsUploadCompleted()
    {
        const int FrameCount = 64;
        const long Budget = 1 << 20;

        var game = new StreamingTextureSwapTests();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        PendingStreamingTexture streaming = null;
        Texture next = null;
        Color[] lastSlice = null;
        var swappedAt = -1;

        game.FrameGameSystem.Draw(0, () =>
        {
            var device = game.GraphicsDevice;
            device.UploadBudget = Budget;

            var current = Texture.New2D(device, 4, 4, PixelFormat.R8G8B8A8_UNorm, new Color[16]);
            streaming = new PendingStreamingTexture(game, current);
            (next, lastSlice) = NewBackgroundTexture(device);
            streaming.SetPending(next);

            // Direct3D 11 uploads the data when it creates the texture
            var swapped = streaming.FlushSync(force: false);
            Assert.Equal(GraphicsDevice.Platform == GraphicsPlatform.Direct3D11, swapped);
            if (swapped)
                swappedAt = 0;
        });
        for (var frame = 1; frame <= FrameCount; frame++)
        {
            var currentFrame = frame;
            game.FrameGameSystem.Draw(frame, () =>
            {
                // Streaming sets the budget at each update
                game.GraphicsDevice.UploadBudget = Budget;
                if (swappedAt >= 0)
                    return;

                var complete = next.IsUploadComplete;
                if (streaming.FlushSync(force: false))
                {
                    Assert.True(complete);
                    swappedAt = currentFrame;
                }
            });
        }
        game.FrameGameSystem.Draw(FrameCount + 1, () =>
        {
            // The budget submitted every piece: once the GPU completed them, the texture swaps (the frames can run faster
            // than a copy queue on a software device)
            if (swappedAt < 0)
            {
                Assert.True(SpinWait.SpinUntil(() => next.IsUploadComplete, TimeSpan.FromSeconds(30)), "The upload did not complete.");
                Assert.True(streaming.FlushSync(force: false));
            }
            Assert.Equal(Width, streaming.Texture.Width);
            Assert.Equal(lastSlice, streaming.Texture.ReadBack<Color>(game.GraphicsContext.CommandList, arrayIndex: SliceCount - 1).Wait());
        });

        RunGameTest(game);
    }

    [Fact]
    public void AForcedSwapUsesTheNewMipsAtOnce()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            device.UploadBudget = 1 << 20;

            var current = Texture.New2D(device, 4, 4, PixelFormat.R8G8B8A8_UNorm, new Color[16]);
            var streaming = new PendingStreamingTexture(game, current);
            var (next, lastSlice) = NewBackgroundTexture(device);
            streaming.SetPending(next);

            // Loading a texture at once, or turning streaming off: the first use takes the upload over, whatever the budget
            Assert.True(streaming.FlushSync(force: true));
            Assert.Equal(lastSlice, streaming.Texture.ReadBack<Color>(game.GraphicsContext.CommandList, arrayIndex: SliceCount - 1).Wait());
        });
    }

    private static (Texture Texture, Color[] LastSlice) NewBackgroundTexture(GraphicsDevice device)
    {
        var slices = new Color[SliceCount][];
        for (var slice = 0; slice < SliceCount; slice++)
        {
            slices[slice] = new Color[Width * Height];
            for (var i = 0; i < slices[slice].Length; i++)
                slices[slice][i] = new Color((byte) i, (byte) (i >> 8), (byte) slice, 255);
        }

        var handles = new GCHandle[SliceCount];
        var boxes = new DataBox[SliceCount];
        try
        {
            for (var slice = 0; slice < SliceCount; slice++)
            {
                handles[slice] = GCHandle.Alloc(slices[slice], GCHandleType.Pinned);
                boxes[slice] = new DataBox(handles[slice].AddrOfPinnedObject(), Width * 4, Width * Height * 4);
            }

            var description = TextureDescription.New2D(Width, Height, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource, arraySize: SliceCount);
            return (Texture.New(device, description, new TextureViewDescription(), boxes, UploadUrgency.Background), slices[SliceCount - 1]);
        }
        finally
        {
            foreach (var handle in handles)
            {
                if (handle.IsAllocated)
                    handle.Free();
            }
        }
    }
}
