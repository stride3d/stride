// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Runtime.InteropServices;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="Buffer.Map"/> keeps a <see cref="CpuAccess.Write"/> or <see cref="CpuAccess.Read"/> Buffer mapped while
///   the GPU uses it, on the devices that have <see cref="GraphicsDeviceFeatures.HasBufferMapping"/>.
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
            Skip.IfNot(device.Features.HasBufferMapping, "The device can't keep a Buffer mapped.");

            // Stays mapped while the GPU reads it, and until it is disposed
            using var upload = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.Write);
            using var destination = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.None);

            Values.CopyTo(MemoryMarshal.Cast<byte, int>(upload.Map()));
            commandList.Copy(upload, destination);

            Assert.Equal(Values, destination.ReadBack<int>(commandList).Wait());
        });
    }

    [SkippableFact]
    public void WhatTheGpuCopiedIsReadOnceItsSubmissionCompleted()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            Skip.IfNot(device.Features.HasBufferMapping, "The device can't keep a Buffer mapped.");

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
    public void MapReturnsTheSameMemoryUntilUnmapAndExcludesMapSubResource()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features.HasBufferMapping, "The device can't keep a Buffer mapped.");

            using var buffer = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.Write);
            using var gpuBuffer = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.None);

            Assert.Throws<InvalidOperationException>(() => { gpuBuffer.Map(); });
            Assert.Throws<InvalidOperationException>(() => buffer.Unmap());

            var first = buffer.Map();
            var second = buffer.Map();
            Assert.Equal(SizeInBytes, first.Length);
            Assert.True(first == second);

            // A discard would replace the memory Map returned
            Assert.Throws<InvalidOperationException>(() => commandList.MapSubResource(buffer, 0, MapMode.WriteDiscard));
            Assert.Throws<InvalidOperationException>(() => buffer.SetData(commandList, Values));
            buffer.Unmap();
            Assert.Throws<InvalidOperationException>(() => buffer.Unmap());

            var subResource = commandList.MapSubResource(buffer, 0, MapMode.WriteDiscard);
            Assert.Throws<InvalidOperationException>(() => { buffer.Map(); });
            commandList.UnmapSubResource(subResource);

            Assert.Equal(SizeInBytes, buffer.Map().Length);
            buffer.Unmap();
        });
    }

    [SkippableFact]
    public void Direct3D11CannotKeepABufferMapped()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            Skip.IfNot(GraphicsDevice.Platform == GraphicsPlatform.Direct3D11, "Only Direct3D 11 maps a Buffer for the GPU to wait for.");

            Assert.False(device.Features.HasBufferMapping);

            using var buffer = Buffer.New(device, SizeInBytes, BufferFlags.VertexBuffer, CpuAccess.Write);
            Assert.Throws<NotSupportedException>(() => { buffer.Map(); });
        });
    }
}
