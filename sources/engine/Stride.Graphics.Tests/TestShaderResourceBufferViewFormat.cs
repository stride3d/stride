// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   A Shader Resource Buffer needs a view format, a structure stride or raw views, which give the size of the elements of its view.
/// </summary>
public class TestShaderResourceBufferViewFormat : GraphicTestGameBase
{
    [SkippableFact]
    public void WithoutViewFormatTheErrorSaysWhatIsMissing()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var data = new int[256];

            var error = Assert.Throws<ArgumentException>(() => Buffer.New(device, data, BufferFlags.ShaderResource, GraphicsResourceUsage.Default));
            Assert.Equal("viewFormat", error.ParamName);
            Assert.Contains("view format", error.Message);

            using var typed = Buffer.New(device, data, BufferFlags.ShaderResource, PixelFormat.R32_UInt);
            Assert.Equal(256, typed.ElementCount);

            using var structured = Buffer.New(device, data, BufferFlags.ShaderResource | BufferFlags.StructuredBuffer, GraphicsResourceUsage.Default);
            Assert.Equal(256, structured.ElementCount);

            using var raw = Buffer.New(device, data, BufferFlags.ShaderResource | BufferFlags.RawBuffer, GraphicsResourceUsage.Default);
            Assert.Equal(256, raw.ElementCount);
        });
    }
}
