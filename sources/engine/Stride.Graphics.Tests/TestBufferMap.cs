// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Runtime.InteropServices;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   On the devices with <see cref="GraphicsDeviceFeatures.HasBufferMapping"/>, <see cref="Buffer.Map"/> keeps a
///   <see cref="CpuAccess.Write"/> or <see cref="CpuAccess.Read"/> Buffer mapped while the GPU uses it, and never waits:
///   a Read Buffer maps once the GPU has run the copies into it. Direct3D 11 can't map a Buffer.
/// </summary>
public class TestBufferMap : GraphicTestGameBase
{
    private static readonly int[] Values = Enumerable.Range(1, 64).Select(i => i * 7).ToArray();

    private const int SizeInBytes = 64 * sizeof(int);

    [SkippableFact]
    public void WhatTheCpuWritesIsCopiedByTheGpu()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features.HasBufferMapping, "The device can't map a Buffer.");

            // Stays mapped while the GPU reads it, and until it is disposed
            using var upload = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.Write);
            using var destination = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.None);

            Values.CopyTo(MemoryMarshal.Cast<byte, int>(upload.Map()));
            commandList.Copy(upload, destination);

            Assert.Equal(Values, destination.ReadBack<int>(commandList).Wait());
        });
    }

    [SkippableFact]
    public void MapReadsACopyOnceItsSubmissionHasCompleted()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features.HasBufferMapping, "The device can't map a Buffer.");
            using var source = Buffer.New(device, Values, BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = Buffer.New(device, SizeInBytes, BufferFlags.None, CpuAccess.Read);

            // Wait submits the copy and waits for it
            commandList.Copy(source, readback);
            Assert.Equal(Values, readback.ReadBack<int>(commandList).Wait());

            // A copy not submitted yet, which writes other values into the first half: Map doesn't wait for it
            using var other = Buffer.New(device, Values.Select(value => -value).ToArray(), BufferFlags.VertexBuffer, CpuAccess.None);
            commandList.CopyBuffer(other, 0, readback, 0, SizeInBytes / 2);
            Assert.Throws<InvalidOperationException>(() => readback.Map());

            commandList.Flush().Wait();
            commandList.Reset();
            var expected = Values.Select((value, i) => i < Values.Length / 2 ? -value : value).ToArray();
            Assert.Equal(expected, MemoryMarshal.Cast<byte, int>(readback.Map()).ToArray());
            readback.Unmap();
        });
    }

    [SkippableFact]
    public void AReadbackBufferStaysMappedWhileTheGpuCopiesIntoIt()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            Skip.IfNot(device.Features.HasBufferMapping, "The device can't map a Buffer.");

            using var source = Buffer.New(device, Values, BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = Buffer.New(device, SizeInBytes, BufferFlags.None, CpuAccess.Read);

            // Mapped before the GPU writes it
            var mapped = readback.Map();
            Assert.Equal(new byte[SizeInBytes], mapped.ToArray());

            using var copy = CommandList.New(device);
            copy.Copy(source, readback);
            device.ExecuteCommandList(copy.Close()).Wait();

            Assert.Equal(Values, MemoryMarshal.Cast<byte, int>(mapped).ToArray());
            readback.Unmap();
        });
    }

    [SkippableFact]
    public void MapReturnsTheSameMemoryUntilUnmap()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features.HasBufferMapping, "The device can't map a Buffer.");

            using var buffer = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.Write);
            using var gpuBuffer = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.None);

            Assert.Throws<InvalidOperationException>(() => { gpuBuffer.Map(); });
            Assert.Throws<InvalidOperationException>(() => buffer.Unmap());

            var first = buffer.Map();
            var second = buffer.Map();
            Assert.Equal(SizeInBytes, first.Length);
            Assert.True(first == second);

            // SetData would give the Buffer new memory, under the memory Map returned
            Assert.Throws<InvalidOperationException>(() => buffer.SetData(commandList, Values));
            buffer.Unmap();
            Assert.Throws<InvalidOperationException>(() => buffer.Unmap());

            Assert.Equal(SizeInBytes, buffer.Map().Length);
            buffer.Unmap();
        });
    }

    [SkippableFact]
    public void Direct3D11CannotMapABuffer()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(GraphicsDevice.Platform == GraphicsPlatform.Direct3D11, "Only Direct3D 11 can't map a Buffer.");

            Assert.False(device.Features.HasBufferMapping);

            using var buffer = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.Write);
            Assert.Throws<NotSupportedException>(() => { buffer.Map(); });

            // A Read Buffer too, even once its copy is done: ReadBack reads it
            using var source = Buffer.New(device, Values, BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = Buffer.New(device, SizeInBytes, BufferFlags.None, CpuAccess.Read);
            commandList.Copy(source, readback);
            Assert.Equal(Values, readback.ReadBack<int>(commandList).Wait());
            Assert.Throws<NotSupportedException>(() => { readback.Map(); });
        });
    }
}
