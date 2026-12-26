// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="CommandList.AllocateTransient"/> gives memory the CPU writes and the GPU reads during the frame.
/// </summary>
public class TestTransientAllocation : GraphicTestGameBase
{
    [Fact]
    public void TheGpuReadsWhatTheCpuWrote()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var values = Enumerable.Range(1, 64).Select(i => i * 7).ToArray();
            using var destination = Buffer.New(device, values.Length * sizeof(int), BufferFlags.VertexBuffer, CpuAccess.None);

            // Not at the start of its Buffer: the copy reads at the offset
            commandList.AllocateTransient(100);
            var allocation = commandList.AllocateTransient(values.Length * sizeof(int));
            values.CopyTo(allocation.AsSpan<int>());

            var region = new ResourceRegion(allocation.Offset, 0, 0, allocation.Offset + allocation.Size, 1, 1);
            commandList.CopyRegion(allocation.Buffer, 0, region, destination, 0);

            Assert.Equal(values, destination.ReadBack<int>(commandList).Wait());
        });
    }

    [Fact]
    public void ReusedMemoryHoldsWhatTheCpuWroteInEachFrame()
    {
        const int Frames = 8;
        const int Count = 1024;
        var game = new TestTransientAllocation();
        game.FrameGameSystem.IsUnitTestFeeding = true;
        var destinations = new Buffer[Frames];
        var buffers = new List<Buffer>();
        var checkedValues = false;

        // No frame waits for the GPU: a Buffer given again before the GPU read it would have the values of a later frame
        for (var frame = 0; frame < Frames; frame++)
        {
            var current = frame;
            game.FrameGameSystem.Draw(current, () =>
            {
                var commandList = game.GraphicsContext.CommandList;
                destinations[current] = Buffer.New(game.GraphicsDevice, Count * sizeof(int), BufferFlags.VertexBuffer, CpuAccess.None);

                var allocation = commandList.AllocateTransient(Count * sizeof(int));
                var values = allocation.AsSpan<int>();
                for (var i = 0; i < Count; i++)
                    values[i] = current * Count + i;
                buffers.Add(allocation.Buffer);

                var region = new ResourceRegion(allocation.Offset, 0, 0, allocation.Offset + allocation.Size, 1, 1);
                commandList.CopyRegion(allocation.Buffer, 0, region, destinations[current], 0);
            });
        }
        game.FrameGameSystem.Draw(Frames, () =>
        {
            Assert.True(buffers.Distinct().Count() < Frames, "No frame was given a Buffer of an earlier frame again.");
            for (var frame = 0; frame < Frames; frame++)
            {
                Assert.Equal(Enumerable.Range(frame * Count, Count), destinations[frame].ReadBack<int>(game.GraphicsContext.CommandList).Wait());
                destinations[frame].Dispose();
            }
            checkedValues = true;
        });

        RunGameTest(game);
        Assert.True(checkedValues);
    }

    [Fact]
    public void AllocationsAreAlignedAndDoNotOverlap()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;

            var allocations = new List<TransientAllocation>();
            foreach (var (size, alignment) in new[] { (3, 1), (100, 16), (4, 4), (1000, 256), (7, 64), (0, 16) })
            {
                var allocation = commandList.AllocateTransient(size, alignment);

                Assert.Equal(size, allocation.Size);
                Assert.Equal(0, allocation.Offset % alignment);
                Assert.True(allocation.Offset + allocation.Size <= allocation.Buffer.SizeInBytes);
                Assert.Equal(CpuAccess.Write, allocation.Buffer.CpuAccess);
                Assert.True(allocation.Buffer.Flags.HasFlag(BufferFlags.VertexBuffer | BufferFlags.IndexBuffer));
                Assert.Equal(GraphicsDevice.Platform != GraphicsPlatform.Direct3D11, allocation.Buffer.Flags.HasFlag(BufferFlags.ConstantBuffer));
                allocations.Add(allocation);
            }

            for (var i = 1; i < allocations.Count; i++)
            {
                if (allocations[i].Buffer == allocations[i - 1].Buffer)
                    Assert.True(allocations[i - 1].Offset + allocations[i - 1].Size <= allocations[i].Offset);
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => commandList.AllocateTransient(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => commandList.AllocateTransient(16, alignment: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => commandList.AllocateTransient(16, alignment: 24));
        });
    }

    [Fact]
    public void TheMemoryBindsAsVertexAndIndexBufferOnFeatureLevel9()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;

            // Feature levels 9.x can't create a Direct3D 11 Buffer that is both: the debug layer breaks on the error
            var vertices = commandList.AllocateTransient(4 * sizeof(float) * 3);
            var indices = commandList.AllocateTransient(3 * sizeof(ushort));
            ReadOnlySpan<ushort> triangle = [0, 1, 2];
            triangle.CopyTo(indices.AsSpan<ushort>());

            commandList.SetVertexBuffer(0, vertices.Buffer, vertices.Offset, 4 * sizeof(float));
            commandList.SetIndexBuffer(indices.Buffer, indices.Offset, false);
        }, GraphicsProfile.Level_9_1);
    }

    [Fact]
    public void AnAllocationLargerThanABufferGetsABufferOfItsOwn()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            const int Size = 5 << 20;

            var allocation = commandList.AllocateTransient(Size);

            Assert.Equal(0, allocation.Offset);
            Assert.True(allocation.Buffer.SizeInBytes >= Size);

            // Written to its end
            allocation.AsSpan<byte>()[^1] = 1;
        });
    }
}
