// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Vulkan, the native objects of a disposed resource are destroyed at a frame end once the GPU is done with them,
///   also in frames that submit only the main Command List.
/// </summary>
public class TestVulkanDeferredRelease : GraphicTestGameBase
{
    [Fact]
    public void DisposedResourcesAreDestroyedAtFrameEnd()
    {
        const int FrameCount = 40;
        const int BufferSize = 16 * 1024 * 1024;

        var game = new TestVulkanDeferredRelease();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        for (var frame = 0; frame < FrameCount; frame++)
        {
            // Cleared on the GPU when created, so that the GPU uses it in this frame
            game.FrameGameSystem.Draw(frame, () => Buffer.New(game.GraphicsDevice, BufferSize, BufferFlags.None, GraphicsResourceUsage.Default).Dispose());
        }

        game.FrameGameSystem.Draw(FrameCount, () =>
        {
            // The native buffer and memory of each frame the GPU may still run, and of this one
            Assert.InRange(game.GraphicsDevice.PendingNativeResourceCount, 0, 2 * (GraphicsDevice.MaxFramesInFlight + 1));
        });

        RunGameTest(game);
    }
}

#endif
