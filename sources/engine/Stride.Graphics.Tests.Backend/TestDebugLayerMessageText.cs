// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11
using System;
using System.Collections.Generic;

using Silk.NET.Direct3D11;
using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
/// The description of a Direct3D 11 debug-layer message is its text, without the terminating zero of the native string.
/// </summary>
public class TestDebugLayerMessageText
{
    [SkippableFact]
    public void DescriptionHasNoTerminatingZero()
    {
        Skip.If(Win32.IsDebuggerPresent(), "A debugger breaks on the error on purpose.");

        var device = GraphicsDevice.New(DeviceCreationFlags.Debug, GraphicsProfile.Level_9_1);
        try
        {
            var descriptions = new List<string>();
            void OnMessage(ref readonly Message message, string description)
            {
                if (message.ID == MessageID.CreateresourceNoVBAndIBBind)
                    descriptions.Add(description);
            }
            device.DeviceInfoQueueMessage += OnMessage;

            // Feature level 9.x forbids a buffer that is both a vertex and an index buffer
            Assert.ThrowsAny<Exception>(() => Buffer.New(device, 64, BufferFlags.VertexBuffer | BufferFlags.IndexBuffer, GraphicsResourceUsage.Default));
            device.ProcessInfoQueueMessages();

            Assert.NotEmpty(descriptions);
            Assert.All(descriptions, description =>
            {
                Assert.NotEmpty(description);
                Assert.DoesNotContain('\0', description);
            });
        }
        finally
        {
            device.Dispose();
        }
    }
}
#endif
