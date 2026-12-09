// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System.Diagnostics;
using System.Linq;

using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   The uploads of initial data and the query read-backs record in Command Allocators of pools, which reset an
///   allocator to reuse it once the GPU is done with it: their number stays bounded however many uploads run.
/// </summary>
public class TestCommandAllocatorReuse : BackendTestGameBase
{
    private const int WarmUpRounds = 20;
    private const int Rounds = 300;

    [Fact]
    public void ManyUploadsAndReadBacksReuseTheirCommandAllocators()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var uploader = device.Uploader;

            // One upload on the copy lane and one on the graphics lane per round
            var large = Enumerable.Range(0, 128 * 128).Select(i => new Color((uint) i)).ToArray();
            var small = Enumerable.Range(0, 16 * 16).Select(i => new Color((uint) i)).ToArray();
            Assert.Same(uploader.CopyLane, uploader.LaneFor(large.Length * 4));
            Assert.Same(uploader.GraphicsLane, uploader.LaneFor(small.Length * 4));

            using var pool = QueryPool.New(device, QueryType.Timestamp, 2);
            var timestamps = new long[2];

            int AllocatorCount()
                => device.CommandAllocators.CreatedCount
                 + uploader.GraphicsLane.AllocatorCount
                 + (uploader.CopyLane != uploader.GraphicsLane ? uploader.CopyLane.AllocatorCount : 0);

            var warmUpCount = 0;
            for (var round = 0; round < WarmUpRounds + Rounds; round++)
            {
                if (round == WarmUpRounds)
                    warmUpCount = AllocatorCount();

                using var largeTexture = Texture.New2D(device, 128, 128, PixelFormat.R8G8B8A8_UNorm, large);
                using var smallTexture = Texture.New2D(device, 16, 16, PixelFormat.R8G8B8A8_UNorm, small);

                commandList.WriteTimestamp(pool, 0);
                commandList.WriteTimestamp(pool, 1);

                // Reading a texture back submits both uploads and the Command List, and waits for them
                Assert.Equal(small, smallTexture.ReadBack<Color>(commandList).Wait());

                // The read-back of the timestamps records in an allocator of the device
                var stopwatch = Stopwatch.StartNew();
                while (!pool.TryGetData(timestamps))
                    Assert.True(stopwatch.ElapsedMilliseconds < 5000, "Timestamps not ready after 5 s");

                if (round == WarmUpRounds + Rounds - 1)
                    Assert.Equal(large, largeTexture.ReadBack<Color>(commandList).Wait());
            }

            // A few more for allocators still in flight when a round starts, never one per round
            Assert.InRange(AllocatorCount(), warmUpCount, warmUpCount + 4);
            Assert.True(uploader.CopyLane.AllocatorCount > 0);
        });
    }
}

#endif
