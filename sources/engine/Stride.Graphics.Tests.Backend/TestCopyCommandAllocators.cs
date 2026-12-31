// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Diagnostics;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Direct3D 12, the uploads of initial data and the query read-backs record into Command Allocators of pools,
///   which reuse each one once the GPU is done with it.
/// </summary>
public class TestCopyCommandAllocators : BackendTestGameBase
{
    [Fact]
    public void UploadsAndReadBacksReuseTheirCommandAllocators()
    {
        const int FrameCount = 150;
        const int WarmUpFrame = 30;
        const int UploadsPerFrame = 40;
        // A texture and a buffer per upload, and a query read-back
        const int CopiesPerFrame = 2 * UploadsPerFrame + 1;
        // Commands of a copy stay allocated until its allocator is reused: on WARP, tens of KiB per copy
        const long MaxMemoryGrowth = 128 * 1024 * 1024;

        var game = new TestCopyCommandAllocators();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        var data = new byte[16 * 16 * 4];
        var timestamps = new long[1];
        QueryPool queryPool = null;
        long warmUpMemory = 0;

        for (var frame = 0; frame < FrameCount; frame++)
        {
            var currentFrame = frame;
            game.FrameGameSystem.Draw(frame, () =>
            {
                var device = game.GraphicsDevice;
                queryPool ??= QueryPool.New(device, QueryType.Timestamp, 1);
                if (currentFrame > 0)
                    queryPool.TryGetData(timestamps);
                game.GraphicsContext.CommandList.WriteTimestamp(queryPool, 0);

                for (var i = 0; i < UploadsPerFrame; i++)
                {
                    Texture.New2D(device, 16, 16, PixelFormat.R8G8B8A8_UNorm, data).Dispose();
                    Buffer.New(device, data, BufferFlags.VertexBuffer, CpuAccess.None).Dispose();
                }

                if (currentFrame == WarmUpFrame)
                    warmUpMemory = GetPrivateMemory();
            });
        }

        game.FrameGameSystem.Draw(FrameCount, () =>
        {
            queryPool.Dispose();

            var device = game.GraphicsDevice;
            var uploader = device.Uploader;
            var allocatorCount = device.CommandAllocators.CreatedCount
                               + uploader.GraphicsLane.AllocatorCount
                               + (uploader.CopyLane != uploader.GraphicsLane ? uploader.CopyLane.AllocatorCount : 0);

            // The copies the GPU may still run when an allocator is needed: those of the frames in flight, and of this one
            Assert.InRange(allocatorCount, 1, (GraphicsDevice.MaxFramesInFlight + 1) * CopiesPerFrame);
            Assert.InRange(GetPrivateMemory() - warmUpMemory, long.MinValue, MaxMemoryGrowth);
        });

        RunGameTest(game);

        static long GetPrivateMemory()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return Process.GetCurrentProcess().PrivateMemorySize64;
        }
    }
}

#endif
