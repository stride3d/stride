// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   Uploads a texture of a 12-byte format after uploads of other sizes. On Vulkan, the copy must start at a multiple of 12
///   in the upload buffer, and the validation layer reports one that doesn't. Direct3D 12 can't write such a format to a
///   CPU-visible texture, so it copies from the upload buffer too.
/// </summary>
public class TestTextureUploadOffset : GraphicTestGameBase
{
    [SkippableFact]
    public void Rgb32TextureUploadsAfterBufferUploads()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features[PixelFormat.R32G32B32_Float].FormatSupport.HasFlag(FormatSupport.Texture2D), "R32G32B32_Float textures are not supported.");

            float[] data = [1, 2, 3];

            // Each 4-byte buffer upload leaves the upload buffer at another offset modulo 12
            for (int i = 0; i < 3; i++)
            {
                using var buffer = Buffer.New(device, in i, BufferFlags.VertexBuffer, GraphicsResourceUsage.Default);
                using var texture = Texture.New2D(device, 1, 1, PixelFormat.R32G32B32_Float, data, usage: GraphicsResourceUsage.Default);
                buffer.SetData(commandList, in i);
                texture.SetData(commandList, data);
                Assert.Equal(data, texture.GetData<float>(commandList));
            }
        });
    }
}
