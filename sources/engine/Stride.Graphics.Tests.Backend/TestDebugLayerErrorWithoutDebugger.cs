// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Silk.NET.Direct3D11;
using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
/// A Direct3D 11 debug-layer error without a debugger reaches the log, and the debug layer goes on working for the other threads.
/// </summary>
public class TestDebugLayerErrorWithoutDebugger
{
    [SkippableFact]
    public void ErrorDoesNotBlockTheDebugLayerOfOtherThreads()
    {
        Skip.If(Win32.IsDebuggerPresent(), "A debugger breaks on the error on purpose.");

        var device = GraphicsDevice.New(DeviceCreationFlags.Debug, GraphicsProfile.Level_9_1);
        var messages = new List<MessageID>();
        void OnMessage(ref readonly Message message, string description) => messages.Add(message.ID);
        device.DeviceInfoQueueMessage += OnMessage;

        // Feature level 9.x forbids a buffer that is both a vertex and an index buffer
        Assert.ThrowsAny<Exception>(() => Buffer.New(device, 64, BufferFlags.VertexBuffer | BufferFlags.IndexBuffer, GraphicsResourceUsage.Default));

        var otherThread = Task.Run(() => Buffer.Vertex.New(device, 64).Dispose());
        // No Dispose when this fails: it would wait on the same lock as the other thread
        Assert.True(otherThread.Wait(TimeSpan.FromSeconds(30)), "A buffer creation on another thread was still waiting 30 seconds after the debug-layer error.");

        device.ProcessInfoQueueMessages();
        Assert.Contains(MessageID.CreateresourceNoVBAndIBBind, messages);

        device.Dispose();
    }
}
#endif
