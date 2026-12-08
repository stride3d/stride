// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Linq;
using System.Runtime.InteropServices;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="CommandList.MapSubResource"/> maps and reports the offset and the length the caller asks for, the same on every API.
/// </summary>
public class TestMapSubResource : GraphicTestGameBase
{
    private static readonly int[] Values = Enumerable.Range(1, 64).Select(i => i * 7).ToArray();

    private const int SizeInBytes = 64 * sizeof(int);

    [Fact]
    public void AMappedBufferReportsItsOffsetAndLength()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            // Direct3D 12 creates a staging Buffer without initial data: the GPU copies it
            using var source = Buffer.Vertex.New(device, Values);
            using var buffer = Buffer.New(device, SizeInBytes, BufferFlags.None, CpuAccess.Read);
            commandList.Copy(source, buffer);

            // Without a length, the whole Buffer
            var mapped = commandList.MapSubResource(buffer, 0, MapMode.Read);
            Assert.Equal(0, mapped.OffsetInBytes);
            Assert.Equal(SizeInBytes, mapped.SizeInBytes);
            Assert.Equal(Values[0], Marshal.ReadInt32(mapped.DataBox.DataPointer));
            commandList.UnmapSubResource(mapped);

            mapped = commandList.MapSubResource(buffer, 0, MapMode.Read, offsetInBytes: 4 * sizeof(int), lengthInBytes: 16 * sizeof(int));
            Assert.Equal(4 * sizeof(int), mapped.OffsetInBytes);
            Assert.Equal(16 * sizeof(int), mapped.SizeInBytes);
            Assert.Equal(Values[4], Marshal.ReadInt32(mapped.DataBox.DataPointer));
            commandList.UnmapSubResource(mapped);

            // With an offset and no length, the rest of the Buffer: Vulkan maps no further than its end
            mapped = commandList.MapSubResource(buffer, 0, MapMode.Read, offsetInBytes: 60 * sizeof(int));
            Assert.Equal(60 * sizeof(int), mapped.OffsetInBytes);
            Assert.Equal(4 * sizeof(int), mapped.SizeInBytes);
            Assert.Equal(Values[60], Marshal.ReadInt32(mapped.DataBox.DataPointer));
            Assert.Equal(Values[63], Marshal.ReadInt32(mapped.DataBox.DataPointer, 3 * sizeof(int)));
            commandList.UnmapSubResource(mapped);
        });
    }
}
