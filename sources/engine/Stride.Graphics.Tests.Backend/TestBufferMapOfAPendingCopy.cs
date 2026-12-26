// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Linq;
using System.Runtime.InteropServices;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="Buffer.Map"/> of a <see cref="CpuAccess.Read"/> Buffer never waits: it throws until the GPU has run the
///   copies into it.
/// </summary>
public class TestBufferMapOfAPendingCopy : BackendTestGameBase
{
    [Fact]
    public void MapThrowsUntilTheGpuHasRunTheCopy()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var values = Enumerable.Range(1, 64).ToArray();
            using var source = Buffer.New(device, values, BufferFlags.VertexBuffer, CpuAccess.None);
            using var readback = Buffer.New(device, values.Length * sizeof(int), BufferFlags.None, CpuAccess.Read);
            using var commandList = CommandList.New(device);

            GpuSyncPoint syncPoint;
            using (var blocker = new QueueBlocker(device, device.GraphicsQueue))
            {
                commandList.Copy(source, readback);
                var recording = commandList.Close();
                Assert.Throws<InvalidOperationException>(() => readback.Map());

                // Submitted, but the GPU can't run it yet
                syncPoint = device.ExecuteCommandList(recording);
                Assert.False(syncPoint.IsCompleted);
                Assert.Throws<InvalidOperationException>(() => readback.Map());
            }

            syncPoint.Wait();
            Assert.Equal(values, MemoryMarshal.Cast<byte, int>(readback.Map()).ToArray());
            readback.Unmap();
        });
    }
}

#endif
