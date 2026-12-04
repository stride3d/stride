// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Vulkan, a Dynamic Buffer mapped with <see cref="MapMode.WriteDiscard"/> takes a new native allocation, reuses the
///   ones the GPU is done with, and releases them once the Buffer stays idle.
/// </summary>
public class TestVulkanDynamicBufferDiscard : BackendTestGameBase
{
    [Fact]
    public void RepeatedDiscardsReuseNativeAllocations()
    {
        const int DiscardsPerFrame = 3;
        const int FrameCount = 50;

        var game = new TestVulkanDynamicBufferDiscard();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        Buffer buffer = null;
        game.FrameGameSystem.Draw(0, () => buffer = Buffer.Vertex.New(game.GraphicsDevice, 16 * 1024, GraphicsResourceUsage.Dynamic));

        for (var frame = 1; frame <= FrameCount; frame++)
        {
            game.FrameGameSystem.Draw(frame, () =>
            {
                var commandList = game.GraphicsContext.CommandList;
                for (var i = 0; i < DiscardsPerFrame; i++)
                    buffer.SetData(commandList, new[] { Color.Red });
            });
        }

        game.FrameGameSystem.Draw(FrameCount + 1, () =>
        {
            Assert.InRange(buffer.NativeAllocationCount, 1, DiscardsPerFrame * (GraphicsDevice.MaxFramesInFlight + 1) + 1);
            buffer.Dispose();
        });

        RunGameTest(game);
    }

    [Fact]
    public void IdleBufferReleasesItsRetiredAllocations()
    {
        const int BurstSize = 20;
        const int IdleFrameCount = 20;
        const int BufferSize = 16 * 1024;

        var game = new TestVulkanDynamicBufferDiscard();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        Buffer buffer = null;
        long memoryBefore = 0;
        game.FrameGameSystem.Draw(0, () =>
        {
            memoryBefore = game.GraphicsDevice.BuffersMemory;
            buffer = Buffer.Vertex.New(game.GraphicsDevice, BufferSize, GraphicsResourceUsage.Dynamic);
        });

        game.FrameGameSystem.Draw(1, () =>
        {
            var commandList = game.GraphicsContext.CommandList;
            for (var i = 0; i < BurstSize; i++)
                buffer.SetData(commandList, new[] { Color.Red });

            Assert.Equal(BurstSize, buffer.RetiredAllocationCount);
            Assert.Equal(memoryBefore + BufferSize * (BurstSize + 1), game.GraphicsDevice.BuffersMemory);
        });

        game.FrameGameSystem.Draw(1 + IdleFrameCount, () =>
        {
            Assert.Equal(0, buffer.RetiredAllocationCount);
            Assert.Equal(memoryBefore + BufferSize, game.GraphicsDevice.BuffersMemory);
            buffer.Dispose();
        });

        RunGameTest(game);
    }
}

#endif
