// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

using Stride.Graphics.Regression;

using static Stride.Graphics.Tests.TestTextureBufferCopies;

namespace Stride.Graphics.Tests;

/// <summary>
///   A <see cref="TextureReadback"/> reads a subresource back once the GPU has run its copy, without waiting for it, and again.
/// </summary>
public class TestTextureReadback : GraphicTestGameBase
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

            var small = RandomBytes(5 * 3 * 4, seed: 3);
            var large = RandomBytes(33 * 17 * 4, seed: 4);
            using var smallTexture = Texture.New2D(device, 5, 3, PixelFormat.R8G8B8A8_UNorm, small);
            using var largeTexture = Texture.New2D(device, 33, 17, PixelFormat.R8G8B8A8_UNorm, large);
            using var readback = new TextureReadback(device);
            Assert.False(readback.IsReady);

            readback.Copy(commandList, smallTexture);
            var pixels = new byte[small.Length];
            if (waitsForSubmission)
            {
                Assert.False(readback.IsReady);
                Assert.False(readback.TryGetData<byte>(pixels));
            }
            else if (!readback.IsReady && readback.TryGetData<byte>(pixels))
            {
                // Not done on the GPU a moment ago: TryGetData doesn't wait, and gives the texels once the GPU is done
                Assert.Equal(small, pixels);
            }

            commandList.Flush().Wait();
            commandList.Reset();
            if (waitsForSubmission)
                Assert.True(readback.IsReady);
            readback.Wait(commandList);
            Assert.True(readback.IsReady);
            Assert.True(readback.TryGetData<byte>(pixels));
            Assert.Equal(small, pixels);

            // Again with a larger subresource: the buffer grows
            readback.Copy(commandList, largeTexture);
            commandList.Flush();
            commandList.Reset();
            readback.Wait(commandList);
            pixels = new byte[large.Length];
            Assert.True(readback.TryGetData<byte>(pixels));
            Assert.Equal(large, pixels);
            Assert.Equal(33, readback.Footprint.Width);
        });
    }

    [SkippableFact]
    public void CopiesMadeBeforeTheGpuRunsTheFirstAreReadNewestFirst()
    {
        PerformTest(game =>
        {
            Skip.If(GraphicsDevice.Platform == GraphicsPlatform.Direct3D11, "Direct3D 11 runs a copy as it records it.");
            var device = game.GraphicsDevice;
            var data = new[] { RandomBytes(4 * 4 * 4, seed: 7), RandomBytes(4 * 4 * 4, seed: 8), RandomBytes(4 * 4 * 4, seed: 9) };
            var textures = data.Select(texels => Texture.New2D(device, 4, 4, PixelFormat.R8G8B8A8_UNorm, texels)).ToArray();
            using var commandList = CommandList.New(device);
            using var readback = new TextureReadback(device);
            var pixels = new byte[data[0].Length];
            try
            {
                // Three frames of a GPU that runs late: each copy goes into a Buffer of its own, none is read yet
                var recordings = new CompiledCommandList[data.Length];
                for (int i = 0; i < data.Length; i++)
                {
                    if (i > 0)
                        commandList.Reset();
                    readback.Copy(commandList, textures[i]);
                    recordings[i] = commandList.Close();
                    Assert.False(readback.IsReady);
                    Assert.False(readback.TryGetData<byte>(pixels));
                }

                // The GPU runs them in order: the newest one it has run is read, and can be read again
                for (int i = 0; i < data.Length; i++)
                {
                    device.ExecuteCommandList(recordings[i]).Wait();
                    Assert.True(readback.IsReady);
                    Assert.True(readback.TryGetData<byte>(pixels));
                    Assert.Equal(data[i], pixels);
                    Assert.True(readback.TryGetData<byte>(pixels));
                    Assert.Equal(data[i], pixels);
                }

                // A copy not run yet leaves the newest one the GPU ran to read
                commandList.Reset();
                readback.Copy(commandList, textures[0]);
                var last = commandList.Close();
                Assert.True(readback.TryGetData<byte>(pixels));
                Assert.Equal(data[2], pixels);
                device.ExecuteCommandList(last).Wait();
                Assert.True(readback.TryGetData<byte>(pixels));
                Assert.Equal(data[0], pixels);
            }
            finally
            {
                foreach (var texture in textures)
                    texture.Dispose();
            }
        });
    }

    [SkippableFact]
    public void PastItsCapacityACopyDropsTheOldestOneTheGpuHasNotRun()
    {
        PerformTest(game =>
        {
            Skip.If(GraphicsDevice.Platform == GraphicsPlatform.Direct3D11, "Direct3D 11 runs a copy as it records it.");
            var device = game.GraphicsDevice;
            var data = new[] { RandomBytes(4 * 4 * 4, seed: 17), RandomBytes(4 * 4 * 4, seed: 18), RandomBytes(4 * 4 * 4, seed: 19) };
            var textures = data.Select(texels => Texture.New2D(device, 4, 4, PixelFormat.R8G8B8A8_UNorm, texels)).ToArray();
            using var commandList = CommandList.New(device);
            using var readback = new TextureReadback(device, capacity: 2);
            var pixels = new byte[data[0].Length];
            try
            {
                var recordings = new CompiledCommandList[data.Length];
                for (int i = 0; i < data.Length; i++)
                {
                    if (i > 0)
                        commandList.Reset();
                    readback.Copy(commandList, textures[i]);
                    recordings[i] = commandList.Close();
                }

                // The third copy went into the Buffer of the first one: running the first recording gives nothing to read
                device.ExecuteCommandList(recordings[0]).Wait();
                Assert.False(readback.IsReady);
                device.ExecuteCommandList(recordings[1]).Wait();
                Assert.True(readback.TryGetData<byte>(pixels));
                Assert.Equal(data[1], pixels);
                device.ExecuteCommandList(recordings[2]).Wait();
                Assert.True(readback.TryGetData<byte>(pixels));
                Assert.Equal(data[2], pixels);
            }
            finally
            {
                foreach (var texture in textures)
                    texture.Dispose();
            }
        });
    }

    [Fact]
    public void AnotherThreadReadsTheCopiesWhileTheRenderThreadCopies()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            const int LastRound = 100;
            using var texture = Texture.New2D(device, 8, 8, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource);
            using var readback = new TextureReadback(device);

            // Each copy holds one byte value, its round: the reader sees whole copies, newer and newer, up to the last one
            var lastSeen = -1;
            var error = (string) null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var reader = Task.Run(() =>
            {
                var texels = new byte[8 * 8 * 4];
                while (!timeout.IsCancellationRequested && lastSeen < LastRound)
                {
                    if (readback.TryGetData<byte>(texels))
                    {
                        int round = texels[0];
                        if (texels.Any(texel => texel != round))
                            error ??= $"Copy {round} is mixed with another one.";
                        if (round < lastSeen)
                            error ??= $"Copy {round} was read after copy {lastSeen}.";
                        Volatile.Write(ref lastSeen, round);
                    }
                    Thread.Yield();
                }
            });

            var data = new byte[8 * 8 * 4];
            for (int round = 0; round <= LastRound; round++)
            {
                Array.Fill(data, (byte) round);
                texture.SetData(commandList, data);
                readback.Copy(commandList, texture);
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
    public void WaitSubmitsTheCopyAndWaitsForIt()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var data = RandomBytes(7 * 5 * 4, seed: 6);
            using var texture = Texture.New2D(device, 7, 5, PixelFormat.R8G8B8A8_UNorm, data);
            using var readback = new TextureReadback(device);

            readback.Copy(commandList, texture);
            var pixels = new byte[data.Length];
            readback.Wait(commandList);
            Assert.True(readback.TryGetData<byte>(pixels));

            Assert.Equal(data, pixels);
        });
    }

    [Fact]
    public void AThreadThatBeganNoFrameWaitsForItsOwnCopy()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var data = RandomBytes(7 * 5 * 4, seed: 10);
            using var texture = Texture.New2D(device, 7, 5, PixelFormat.R8G8B8A8_UNorm, data);
            using var readback = new TextureReadback(device);

            // The thread of the frame only waits: the other one is alone to use the Command List
            var pixels = new byte[data.Length];
            var reader = Task.Run(() =>
            {
                readback.Copy(commandList, texture);
                readback.Wait(commandList);
                return readback.TryGetData<byte>(pixels);
            });
            Assert.True(reader.Wait(TimeSpan.FromSeconds(30)), "The wait never ends.");

            Assert.True(reader.Result);
            Assert.Equal(data, pixels);
        });
    }

    [Fact]
    public void AReadbackReadsABoxOfA3DTexture()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var texels = RandomBytes(8 * 8 * 4 * 4, seed: 40);
            using var texture = Texture.New3D(device, 8, 8, 4, PixelFormat.R8G8B8A8_UNorm, texels);
            var box = new ResourceRegion(2, 1, 1, 6, 7, 3);

            using var readback = new TextureReadback(device);
            readback.Copy(commandList, texture, subresource: 0, box);
            var result = new byte[readback.Footprint.TightSize];
            readback.Wait(commandList);
            Assert.True(readback.TryGetData<byte>(result));

            var expected = new byte[4 * 6 * 2 * 4];
            for (int slice = 0; slice < 2; slice++)
                for (int row = 0; row < 6; row++)
                    texels.AsSpan((((1 + slice) * 8 + 1 + row) * 8 + 2) * 4, 4 * 4).CopyTo(expected.AsSpan(((slice * 6) + row) * 4 * 4));
            Assert.Equal(expected, result);
        });
    }
}
