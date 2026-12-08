// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   A <see cref="BufferReadback"/> reads a range of a Buffer back once the GPU has run its copy, without waiting for it, and again.
/// </summary>
public class TestBufferReadback : GraphicTestGameBase
{
    [Fact]
    public void AReadbackIsReadyOnceItsSubmissionCompletesAndCanBeReused()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            // Direct3D 11 has no submission to wait for: the copy can be done at once (WARP), or not yet
            var waitsForSubmission = GraphicsDevice.Platform != GraphicsPlatform.Direct3D11;

            var values = Enumerable.Range(1000, 256).ToArray();
            using var source = Buffer.New(device, values, BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = new BufferReadback(device);
            Assert.False(readback.IsReady);

            // A range in the middle
            readback.Copy(commandList, source, offset: 10 * sizeof(int), size: 6 * sizeof(int));
            Assert.Equal(6 * sizeof(int), readback.Size);
            var some = new int[6];
            if (waitsForSubmission)
            {
                Assert.False(readback.IsReady);
                Assert.False(readback.TryGetData<int>(some));
            }

            commandList.Flush().Wait();
            commandList.Reset();
            if (waitsForSubmission)
                Assert.True(readback.IsReady);
            readback.Wait(commandList);
            Assert.True(readback.IsReady);
            Assert.True(readback.TryGetData<int>(some));
            Assert.Equal(values[10..16], some);

            // Again with the rest of the Buffer from an offset: the buffer grows
            readback.Copy(commandList, source, offset: 4 * sizeof(int));
            commandList.Flush();
            commandList.Reset();
            readback.Wait(commandList);
            var rest = new int[252];
            Assert.True(readback.TryGetData<int>(rest));
            Assert.Equal(values[4..], rest);
        });
    }

    [Fact]
    public void WaitSubmitsTheCopyAndWaitsForIt()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var values = Enumerable.Range(0, 64).Select(i => i * 3.5f).ToArray();
            using var source = Buffer.New(device, values, BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = new BufferReadback(device);

            readback.Copy(commandList, source);
            var result = new float[64];
            readback.Wait(commandList);
            Assert.True(readback.TryGetData<float>(result));

            Assert.Equal(values, result);
        });
    }

    [Fact]
    public void AnotherThreadReadsTheCopiesWhileTheRenderThreadCopies()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            const int Count = 64;
            const int LastRound = 100;
            using var source = Buffer.New(device, Count * sizeof(int), BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = new BufferReadback(device);

            // Each copy holds one value, its round: the reader sees whole copies, newer and newer, up to the last one
            var lastSeen = -1;
            var error = (string) null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var reader = Task.Run(() =>
            {
                var values = new int[Count];
                while (!timeout.IsCancellationRequested && lastSeen < LastRound)
                {
                    if (readback.TryGetData<int>(values))
                    {
                        var round = values[0];
                        if (values.Any(value => value != round))
                            error ??= $"Copy {round} is mixed with another one.";
                        if (round < lastSeen)
                            error ??= $"Copy {round} was read after copy {lastSeen}.";
                        Volatile.Write(ref lastSeen, round);
                    }
                    Thread.Yield();
                }
            });

            var data = new int[Count];
            for (int round = 0; round <= LastRound; round++)
            {
                Array.Fill(data, round);
                source.SetData(commandList, data);
                readback.Copy(commandList, source);
                commandList.Flush();
                commandList.Reset();
            }

            // On Direct3D 11 the reader sees a copy once the render thread maps it, at a Flush or the start of a frame
            while (!reader.IsCompleted && !timeout.IsCancellationRequested)
            {
                commandList.Flush();
                commandList.Reset();
                Thread.Sleep(1);
            }
            reader.Wait();

            Assert.Null(error);
            Assert.Equal(LastRound, lastSeen);
        });
    }

    [Fact]
    public void ARangeOutsideTheBufferOrAReadWriteBufferThrows()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var source = Buffer.New(device, 64, BufferFlags.VertexBuffer, CpuAccess.None);
            using var readWrite = Buffer.Readback.New(device, 64);
            using var readback = new BufferReadback(device);

            Assert.Throws<ArgumentException>(() => readback.Copy(commandList, source, offset: 32, size: 40));
            Assert.Throws<ArgumentException>(() => readback.Copy(commandList, source, offset: 72));
            Assert.Throws<ArgumentException>(() => readback.Copy(commandList, readWrite));

            readback.Copy(commandList, source);
            Assert.Throws<ArgumentException>(() => readback.TryGetData<byte>(new byte[63]));
        });
    }
}
