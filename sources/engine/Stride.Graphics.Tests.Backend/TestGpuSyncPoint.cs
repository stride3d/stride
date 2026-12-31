// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

using Stride.Core.Mathematics;

namespace Stride.Graphics.Tests;

/// <summary>
///   A submission returns the <see cref="GpuSyncPoint"/> of its execution, which the CPU can check or wait for.
/// </summary>
public class TestGpuSyncPoint : BackendTestGameBase
{
#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
    [Fact]
    public void TheSyncPointOfAFlushIsCompletedOnceItsWaitReturns()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            using var target = Texture.New2D(device, 64, 64, PixelFormat.R8G8B8A8_UNorm, TextureFlags.RenderTarget);
            using var commandList = CommandList.New(device);

            commandList.Clear(target, Color.Red);
            var syncPoint = commandList.Flush();
            commandList.Reset();

            Assert.NotNull(syncPoint.Fence);
            syncPoint.Wait();
            Assert.True(syncPoint.IsCompleted);
            Assert.True(syncPoint.Wait(0));

            // A later submission ends at a later point of the same queue
            commandList.Clear(target, Color.Blue);
            var nextSyncPoint = device.ExecuteCommandList(commandList.Close());
            commandList.Reset();
            Assert.Same(syncPoint.Fence, nextSyncPoint.Fence);
            Assert.True(nextSyncPoint.Value > syncPoint.Value);
            Assert.True(nextSyncPoint.Wait(Timeout.Infinite));
        });
    }

    [Fact]
    public void AWaitWithANegativeTimeoutOtherThanInfiniteThrows()
    {
        PerformTest(game =>
        {
            using var commandList = CommandList.New(game.GraphicsDevice);
            var syncPoint = commandList.Flush();
            commandList.Reset();

            // Also when the sync point is already completed, and for the default value
            syncPoint.Wait();
            Assert.Throws<ArgumentOutOfRangeException>(() => syncPoint.Wait(-2));
            Assert.Throws<ArgumentOutOfRangeException>(() => default(GpuSyncPoint).Wait(int.MinValue));
            Assert.True(default(GpuSyncPoint).IsCompleted);
        });
    }
#endif

#if STRIDE_GRAPHICS_API_DIRECT3D11
    [SkippableFact]
    public void ASyncPointOfDirect3D11IsCompletedOnceTheGpuRunsTheWorkBeforeIt()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.If(device.GraphicsFence is null, "The driver has no ID3D11Fence.");
            using var target = Texture.New2D(device, 64, 64, PixelFormat.R8G8B8A8_UNorm, TextureFlags.RenderTarget);

            // The context waits for the test, so the GPU can't run the clear yet
            using var blocker = new ContextBlocker(device);
            commandList.Clear(target, Color.Red);
            var syncPoint = commandList.Flush();
            Assert.Same(device.GraphicsFence, syncPoint.Fence);
            Assert.False(syncPoint.IsCompleted);
            Assert.False(syncPoint.Wait(0));

            // Another thread waits for it, without the device context
            var waited = Task.Run(() => syncPoint.Wait(30_000));
            Assert.False(waited.Wait(200));
            blocker.Release();
            Assert.True(waited.Result);
            Assert.True(syncPoint.IsCompleted);

            // A later Flush ends at a later point
            commandList.Clear(target, Color.Blue);
            var nextSyncPoint = commandList.Flush();
            Assert.True(nextSyncPoint.Value > syncPoint.Value);
            Assert.True(nextSyncPoint.Wait(30_000));
        });
    }

    [SkippableFact]
    public void ACopyIntoAReadbackBufferOfDirect3D11IsPendingUntilTheNextSignal()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.If(device.GraphicsFence is null, "The driver has no ID3D11Fence.");
            using var source = Buffer.New(device, new int[16], BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = Buffer.New(device, 16 * sizeof(int), BufferFlags.None, CpuAccess.Read);

            commandList.Copy(source, readback);
            Assert.NotEqual(0, readback.UpdatingRecording);

            var syncPoint = commandList.Flush();
            Assert.Equal(0, readback.UpdatingRecording);
            Assert.Equal(syncPoint.Value, readback.WriteSyncPoint.Value);
            Assert.True(syncPoint.Wait(30_000));
        });
    }
#endif
}
