// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Direct3D 12, a disposed Query Pool keeps its native objects until the GPU is done with them.
/// </summary>
public unsafe class TestQueryPoolRelease : GraphicTestGameBase
{
    [Fact]
    public void DisposeWhileTheGpuStillUsesThePool()
    {
        var game = new TestQueryPoolRelease();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        var timestamps = new long[1];
        QueryPool queryPool = null;
        ComPtr<ID3D12Fence> blocker = default;

        game.FrameGameSystem.Draw(0, () =>
        {
            queryPool = QueryPool.New(game.GraphicsDevice, QueryType.Timestamp, 1);
            game.GraphicsContext.CommandList.WriteTimestamp(queryPool, 0);
        });
        game.FrameGameSystem.Draw(1, () =>
        {
            var device = game.GraphicsDevice;
            HResult result = device.NativeDevice.CreateFence(InitialValue: 0, FenceFlags.None, out blocker);
            Assert.True(result.IsSuccess);

            // The GPU runs nothing queued from here until the blocker is signaled: the read-back and the timestamp
            // of this frame wait for it
            result = device.NativeCommandQueue.Wait(blocker, Value: 1);
            Assert.True(result.IsSuccess);

            queryPool.TryGetData(timestamps);
            game.GraphicsContext.CommandList.WriteTimestamp(queryPool, 0);
        });
        game.FrameGameSystem.Draw(2, () =>
        {
            // The debug layer reports native objects released before the GPU ran the commands that use them
            queryPool.Dispose();
            blocker.Signal(1);
        });
        game.FrameGameSystem.Draw(3, () => blocker.Dispose());

        RunGameTest(game);
    }
}

#endif
