// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   A background upload goes in pieces, which the end of each frame submits while the pieces in flight stay within the
///   upload budget, unless a Command List or a CPU access needs the resource earlier.
/// </summary>
public class TestUploadBudget : BackendTestGameBase
{
    private const int Size = 512;
    private const int SliceCount = 8;
    private const long SliceSize = Size * Size * 4;

    // Enough frames to submit the pieces of a texture, also when the copy queue is blocked in the first ones
    private const int FrameCount = 8;

    [Fact]
    public void TheBackgroundPiecesOfAFrameStayWithinTheBudget()
    {
        const long Budget = 2 * SliceSize;
        var previousPieceSize = ResourceUploader.PieceSize;
        ResourceUploader.PieceSize = SliceSize;
        try
        {
            var game = new TestUploadBudget();
            game.FrameGameSystem.IsUnitTestFeeding = true;

            Texture texture = null;
            Color[][] slices = null;
            var frameSizes = new List<long>();

            game.FrameGameSystem.Draw(0, () =>
            {
                var device = game.GraphicsDevice;
                device.UploadBudget = Budget;
                (texture, slices) = NewBackgroundTexture(device);
                Assert.False(texture.IsUploadComplete);
            });
            for (var frame = 1; frame <= FrameCount; frame++)
            {
                var isLastPieceSubmitted = frame >= SliceCount * SliceSize / Budget;
                game.FrameGameSystem.Draw(frame, () =>
                {
                    // Streaming sets the budget at each update
                    game.GraphicsDevice.UploadBudget = Budget;
                    frameSizes.Add(game.GraphicsDevice.Uploader.LastFrameBackgroundSize);
                    WaitForSubmittedPieces(game.GraphicsDevice);
                    Assert.Equal(isLastPieceSubmitted, texture.IsUploadComplete);
                });
            }
            game.FrameGameSystem.Draw(FrameCount + 1, () =>
            {
                for (var slice = 0; slice < SliceCount; slice++)
                    Assert.Equal(slices[slice], texture.ReadBack<Color>(game.GraphicsContext.CommandList, arrayIndex: slice).Wait());
                texture.Dispose();
            });

            RunGameTest(game);

            Assert.Equal([Budget, Budget, Budget, Budget, 0, 0, 0, 0], frameSizes);
        }
        finally
        {
            ResourceUploader.PieceSize = previousPieceSize;
        }
    }

    [SkippableFact]
    public void TheBudgetCountsThePiecesInFlight()
    {
        const long Budget = 2 * SliceSize;
        var previousPieceSize = ResourceUploader.PieceSize;
        ResourceUploader.PieceSize = SliceSize;
        try
        {
            var game = new TestUploadBudget();
            game.FrameGameSystem.IsUnitTestFeeding = true;

            Texture texture = null;
            Color[][] slices = null;
            QueueBlocker blocker = null;
            var frameSizes = new List<long>();
            const int BlockedFrames = 4;

            game.FrameGameSystem.Draw(0, () =>
            {
                var device = game.GraphicsDevice;
                Skip.If(device.Uploader.BackgroundLane.IsOnGraphicsQueue, "Without a copy queue, the frames would wait for the blocked queue.");
                device.UploadBudget = Budget;
                // The pieces submitted at the end of this frame can't complete until the test releases the queue
                blocker = new QueueBlocker(device, device.Uploader.BackgroundLane.Queue);
                (texture, slices) = NewBackgroundTexture(device);
            });
            for (var frame = 1; frame <= FrameCount; frame++)
            {
                var currentFrame = frame;
                game.FrameGameSystem.Draw(frame, () =>
                {
                    game.GraphicsDevice.UploadBudget = Budget;
                    frameSizes.Add(game.GraphicsDevice.Uploader.LastFrameBackgroundSize);
                    if (currentFrame == BlockedFrames)
                        blocker.Release();
                    if (currentFrame >= BlockedFrames)
                        WaitForSubmittedPieces(game.GraphicsDevice);
                });
            }
            game.FrameGameSystem.Draw(FrameCount + 1, () =>
            {
                for (var slice = 0; slice < SliceCount; slice++)
                    Assert.Equal(slices[slice], texture.ReadBack<Color>(game.GraphicsContext.CommandList, arrayIndex: slice).Wait());
                texture.Dispose();
                blocker.Dispose();
            });

            RunGameTest(game);

            // Frame 0 submits a budget; while it can't complete, the next frames submit nothing
            Assert.Equal([Budget, 0, 0, 0, Budget, Budget, Budget, 0], frameSizes);
        }
        finally
        {
            ResourceUploader.PieceSize = previousPieceSize;
        }
    }

    [Fact]
    public void ACommandListThatUsesABackgroundUploadSubmitsThePiecesUpToIt()
    {
        var previousPieceSize = ResourceUploader.PieceSize;
        ResourceUploader.PieceSize = SliceSize;
        try
        {
            PerformTest(game =>
            {
                var device = game.GraphicsDevice;
                device.UploadBudget = SliceSize;
                var (first, firstSlices) = NewBackgroundTexture(device);
                var (second, _) = NewBackgroundTexture(device);
                using var _first = first;
                using var _second = second;

                // ReadBack copies the first texture in a Command List, whose submission can't wait for the budget; the
                // pieces of the second one, after it, still wait
                Assert.Equal(firstSlices[SliceCount - 1], first.ReadBack<Color>(game.GraphicsContext.CommandList, arrayIndex: SliceCount - 1).Wait());
                Assert.True(device.Uploader.BackgroundLane.HasPending);
                Assert.False(second.PendingUpload.IsSubmitted);
            });
        }
        finally
        {
            ResourceUploader.PieceSize = previousPieceSize;
        }
    }

    [Fact]
    public void ATextureDestroyedBeforeItsPiecesAreSubmittedSubmitsThemFirst()
    {
        var previousPieceSize = ResourceUploader.PieceSize;
        ResourceUploader.PieceSize = SliceSize;
        try
        {
            var game = new TestUploadBudget();
            game.FrameGameSystem.IsUnitTestFeeding = true;

            game.FrameGameSystem.Draw(0, () =>
            {
                var device = game.GraphicsDevice;
                device.UploadBudget = 1;
                var (texture, _) = NewBackgroundTexture(device);
                Assert.True(device.Uploader.BackgroundLane.HasPending);

                // The native resource is released once this frame completes: its copies can't wait for the next budgets
                texture.Dispose();
                Assert.False(device.Uploader.BackgroundLane.HasPending);
            });

            // The frames whose budgets would have submitted the pieces, with the debug layer or the validation watching
            for (var frame = 1; frame <= SliceCount; frame++)
                game.FrameGameSystem.Draw(frame, () => game.GraphicsDevice.UploadBudget = 1);

            RunGameTest(game);
        }
        finally
        {
            ResourceUploader.PieceSize = previousPieceSize;
        }
    }

    // The end of a frame submits the next pieces only once the ones in flight are completed
    private static void WaitForSubmittedPieces(GraphicsDevice device) => device.Uploader.BackgroundLane.Queue.Fence.LastSignaled.Wait();

    private static (Texture Texture, Color[][] Slices) NewBackgroundTexture(GraphicsDevice device)
    {
        var slices = Enumerable.Range(0, SliceCount)
            .Select(slice => Enumerable.Range(0, Size * Size).Select(i => new Color((byte) i, (byte) (i >> 8), (byte) slice, 255)).ToArray())
            .ToArray();

        var handles = slices.Select(slice => GCHandle.Alloc(slice, GCHandleType.Pinned)).ToArray();
        try
        {
            var boxes = handles.Select(handle => new DataBox(handle.AddrOfPinnedObject(), Size * 4, (int) SliceSize)).ToArray();
            var description = TextureDescription.New2D(Size, Size, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource, arraySize: SliceCount);
            var texture = Texture.New(device, description, new TextureViewDescription(), boxes, UploadUrgency.Background);
            return (texture, slices);
        }
        finally
        {
            foreach (var handle in handles)
                handle.Free();
        }
    }
}

#endif
