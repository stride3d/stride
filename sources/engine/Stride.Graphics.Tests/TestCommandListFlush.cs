// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11
using System;
using System.Diagnostics;
using System.Threading;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
#endif
using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   Flushing a Command List. Reading a Texture back flushes it on Direct3D 12 and Vulkan: the draws recorded after it
///   still use the state bound before it. On Direct3D 11, <see cref="CommandList.Flush"/> sends what the immediate
///   context recorded to the GPU, as a frame with no swap-chain present (headless) has nothing else to send it.
/// </summary>
public class TestCommandListFlush : GraphicTestGameBase
{
    [Fact]
    public void DrawsAfterAReadBackKeepTheBoundState()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var red = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new[] { Color.Red });
            using var blue = Texture.New2D(device, 1, 1, PixelFormat.R8G8B8A8_UNorm, new[] { Color.Blue });
            using var target = Texture.New2D(device, 2, 1, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource | TextureFlags.RenderTarget);
            using var spriteBatch = new SpriteBatch(device);

            commandList.Clear(target, Color.Black);
            commandList.SetRenderTargetAndViewport(null, target);

            // Immediate: Begin binds the pipeline state and the index buffer once for the whole session
            spriteBatch.Begin(game.GraphicsContext, SpriteSortMode.Immediate, BlendStates.Opaque);
            spriteBatch.Draw(red, new RectangleF(0, 0, 1, 1), Color4.White);
            Assert.Equal(Color.Blue, blue.GetData<Color>(commandList)[0]);
            spriteBatch.Draw(blue, new RectangleF(1, 0, 1, 1), Color4.White);
            spriteBatch.End();

            var pixels = target.GetData<Color>(commandList);
            Assert.Equal(Color.Red, pixels[0]);
            Assert.Equal(Color.Blue, pixels[1]);
        });
    }

#if STRIDE_GRAPHICS_API_DIRECT3D11
    [SkippableFact]
    public unsafe void FlushedCommandsReachTheGpuWithoutAnotherFlush()
    {
        PerformTest(game =>
        {
            const int S_FALSE = 1;

            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var context = device.NativeDeviceContext;
            using var target = Texture.New2D(device, 64, 64, PixelFormat.R8G8B8A8_UNorm, TextureFlags.RenderTarget);

            var description = new QueryDesc(Query.Event);
            ComPtr<ID3D11Query> query = default;
            HResult result = device.NativeDevice.Handle->CreateQuery(in description, ref query);
            result.Throw();
            try
            {
                commandList.Clear(target, Color.Red);
                context.Handle->End(query);
                commandList.Flush();

                // Polled without a flush, so that only Flush can have sent the commands
                var completed = 0;
                var stopwatch = Stopwatch.StartNew();
                while (context.Handle->GetData(query, ref completed, sizeof(int), (int) AsyncGetdataFlag.Donotflush) == S_FALSE)
                {
                    Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "The GPU did not reach the commands: Flush did not send them.");
                    Thread.Sleep(1);
                }
            }
            finally
            {
                query.Dispose();
            }
        });
    }
#endif
}
