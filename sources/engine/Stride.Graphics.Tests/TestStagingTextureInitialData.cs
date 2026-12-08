// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Diagnostics;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Direct3D 12, the temporary texture that uploads the initial data of a staging texture is released at a frame end
///   once the GPU is done with it, also in frames that submit only the main Command List.
/// </summary>
public class TestStagingTextureInitialData : GraphicTestGameBase
{
    [Fact]
    public void TemporaryTexturesAreReleasedAtFrameEnd()
    {
        const int FrameCount = 150;
        const int WarmUpFrame = 30;
        const int TexturesPerFrame = 40;
        // Each temporary texture takes at least 64 KiB, so keeping those after warm-up would take about 300 MiB
        const long MaxMemoryGrowth = 128 * 1024 * 1024;

        var game = new TestStagingTextureInitialData();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        var data = new byte[16 * 16 * 4];
        long warmUpMemory = 0;

        for (var frame = 0; frame < FrameCount; frame++)
        {
            var currentFrame = frame;
            game.FrameGameSystem.Draw(frame, () =>
            {
                for (var i = 0; i < TexturesPerFrame; i++)
                    Texture.New2D(game.GraphicsDevice, 16, 16, PixelFormat.R8G8B8A8_UNorm, data, TextureFlags.None, GraphicsResourceUsage.Staging).Dispose();

                if (currentFrame == WarmUpFrame)
                    warmUpMemory = GetPrivateMemory();
            });
        }

        game.FrameGameSystem.Draw(FrameCount, () =>
        {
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
