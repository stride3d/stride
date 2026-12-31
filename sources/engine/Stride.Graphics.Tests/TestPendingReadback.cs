// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

using Stride.Core.Diagnostics;
using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   A <see cref="PendingReadback{T}"/> gives its data once, to a <see cref="PendingReadback{T}.Wait()"/> or a
///   <see cref="PendingReadback{T}.TryGetData"/> on any thread, and expires when nobody reads it.
/// </summary>
public class TestPendingReadback : GraphicTestGameBase
{
    [Fact]
    public void WaitReadsTheDataOnce()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var values = Enumerable.Range(1000, 256).ToArray();
            using var source = Buffer.New(device, values, BufferFlags.VertexBuffer, CpuAccess.None);

            var pending = source.ReadBack<int>(commandList);
            Assert.Equal(256, pending.Length);
            Assert.Equal(values, pending.Wait());

            // Read once: any later read of the struct, or of a copy of it, throws
            var copy = pending;
            Assert.Contains("read already", Assert.Throws<InvalidOperationException>(() => copy.Wait()).Message);
            Assert.Throws<InvalidOperationException>(() => pending.TryGetData(new int[256]));
            Assert.Throws<InvalidOperationException>(() => pending.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => default(PendingReadback<int>).Wait());

            // A range, into a span
            var some = new int[6];
            source.ReadBack<int>(commandList, offset: 10, count: 6).Wait(some);
            Assert.Equal(values[10..16], some);
            Assert.Throws<ArgumentException>(() => source.ReadBack<int>(commandList).Wait(new int[255]));
            Assert.Throws<ArgumentOutOfRangeException>(() => source.ReadBack<int>(commandList, offset: 250, count: 7));
        });
    }

    [Fact]
    public void WaitReadsASubmittedCopyWhileTheCommandListIsClosed()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            // Large, so that the GPU still copies when the wait starts
            var values = Enumerable.Range(0, 4 * 1024 * 1024).ToArray();
            using var source = Buffer.New(game.GraphicsDevice, values, BufferFlags.VertexBuffer, CpuAccess.None);

            var pending = source.ReadBack<int>(commandList);
            commandList.Flush();
            var result = pending.Wait();
            commandList.Reset();

            Assert.Equal(values, result);
        });
    }

    [Fact]
    public void TryGetDataNeverWaits()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var values = Enumerable.Range(0, 64).Select(i => i * 3.5f).ToArray();
            using var source = Buffer.New(device, values, BufferFlags.VertexBuffer, CpuAccess.None);

            var pending = source.ReadBack<float>(commandList);
            var result = new float[64];
            // Direct3D 11 has no submission to wait for: the copy can be done at once (WARP), or not yet
            if (GraphicsDevice.Platform != GraphicsPlatform.Direct3D11)
            {
                Assert.False(pending.IsCompleted);
                Assert.False(pending.TryGetData(result));
            }

            commandList.Flush().Wait();
            commandList.Reset();
            Assert.True(pending.IsCompleted);
            Assert.True(pending.TryGetData(result));
            Assert.Equal(values, result);
            Assert.Throws<InvalidOperationException>(() => pending.TryGetData(result));
        });
    }

    [Fact]
    public void AReadBackNobodyReadsExpires()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var source = Buffer.New(device, Enumerable.Range(0, 16).ToArray(), BufferFlags.VertexBuffer, CpuAccess.None);

            var pending = source.ReadBack<int>(commandList);
            commandList.Flush().Wait();
            commandList.Reset();

            // A frame before the expiry keeps it, the frame of the expiry takes it back
            device.Readbacks.EndFrame(device.FrameNumber + ReadbackPool.ExpiryFrames - 1);
            Assert.True(pending.IsCompleted);
            device.Readbacks.EndFrame(device.FrameNumber + ReadbackPool.ExpiryFrames);
            Assert.Contains("expired", Assert.Throws<InvalidOperationException>(() => pending.Wait()).Message);

            // Its memory serves the next read-back
            Assert.Equal(Enumerable.Range(0, 16), source.ReadBack<int>(commandList).Wait());
        });
    }

    [Fact]
    public void AWorkerThreadReadsWithTryGetData()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var values = Enumerable.Range(7, 128).ToArray();
            using var source = Buffer.New(device, values, BufferFlags.VertexBuffer, CpuAccess.None);

            var pending = source.ReadBack<int>(commandList);
            commandList.Flush();
            commandList.Reset();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var reader = Task.Run(() =>
            {
                var result = new int[128];
                while (!timeout.IsCancellationRequested)
                {
                    if (pending.TryGetData(result))
                        return result;
                    Thread.Yield();
                }
                return null;
            });

            // On Direct3D 11 the worker sees the copy once the render thread maps it, at a Flush or the start of a frame
            while (!reader.IsCompleted)
            {
                commandList.Flush();
                commandList.Reset();
                Thread.Sleep(1);
            }

            Assert.Equal(values, reader.Result);
            Assert.Throws<InvalidOperationException>(() => pending.TryGetData(new int[128]));
        });
    }

    [Fact]
    public void AReadBufferIsReadInPlace()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var values = Enumerable.Range(3, 32).ToArray();
            using var source = Buffer.New(device, values, BufferFlags.VertexBuffer, CpuAccess.None);
            using var readbackBuffer = Buffer.Readback.New(device, 32 * sizeof(int));

            commandList.CopyBuffer(source, 0, readbackBuffer, 0, 32 * sizeof(int));
            Assert.Equal(values, readbackBuffer.ReadBack<int>(commandList).Wait());
            Assert.Equal(values[4..8], readbackBuffer.ReadBack<int>(commandList, offset: 4, count: 4).Wait());
        });
    }

    [Fact]
    public void AWaitInARunningFrameWarnsOncePerCallSite()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var source = Buffer.New(device, Enumerable.Range(0, 1024).ToArray(), BufferFlags.VertexBuffer, CpuAccess.None);

            // Past the first frames, which fill the frames in flight
            while (device.FrameNumber <= GraphicsDevice.MaxFramesInFlight)
            {
                device.End();
                device.Begin();
            }

            var warnings = new List<string>();
            void OnMessage(ILogMessage message)
            {
                if (message.Module == "Graphics" && message.Type == LogMessageType.Warning && message.Text.Contains("for the GPU"))
                {
                    lock (warnings)
                        warnings.Add(message.Text);
                }
            }

            GpuStalls.ResetReportedSites();
            GlobalLogger.GlobalMessageLogged += OnMessage;
            try
            {
                // The copy is not submitted yet: each Wait waits
                for (int i = 0; i < 3; i++)
                    source.ReadBack<int>(commandList).Wait();
            }
            finally
            {
                GlobalLogger.GlobalMessageLogged -= OnMessage;
            }

            var warning = Assert.Single(warnings);
            Assert.Contains("PendingReadback.Wait waited", warning);
            // The file and the line, or the type and the method without debug information
            Assert.Contains(nameof(TestPendingReadback), warning);
        });
    }
}
