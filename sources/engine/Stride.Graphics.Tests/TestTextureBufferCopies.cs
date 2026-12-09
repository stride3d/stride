// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Runtime.InteropServices;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="CommandList.CopyTextureToBuffer"/> and <see cref="CommandList.CopyBufferToTexture"/> move the texels of
///   a subresource to and from a Buffer at its footprint, on every API.
/// </summary>
public class TestTextureBufferCopies : GraphicTestGameBase
{
    public static TheoryData<PixelFormat> Formats =>
    [
        PixelFormat.R8G8B8A8_UNorm, PixelFormat.B8G8R8A8_UNorm, PixelFormat.R8_UNorm, PixelFormat.R16G16_Float,
        PixelFormat.R32_Float, PixelFormat.R10G10B10A2_UNorm, PixelFormat.R32G32B32A32_Float,
        PixelFormat.BC1_UNorm, PixelFormat.BC3_UNorm, PixelFormat.BC7_UNorm,
    ];

    [SkippableTheory]
    [MemberData(nameof(Formats))]
    public void MipsAndArraySlicesRoundTrip(PixelFormat format)
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            Skip.IfNot(device.Features[format].FormatSupport.HasFlag(FormatSupport.Texture2D), $"{format} textures are not supported.");

            // Block-compressed textures start at a whole number of blocks; their smaller mips don't
            var (width, height) = format.IsCompressed ? (36, 20) : (37, 21);
            RoundTrip(game, TextureDescription.New2D(width, height, mipCount: 3, format, TextureFlags.ShaderResource, arraySize: 2));
        });
    }

    [Fact]
    public void DepthSlicesOfA3DTextureRoundTrip()
    {
        PerformTest(game => RoundTrip(game, TextureDescription.New3D(17, 9, 5, mipCount: 2, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource)));
    }

    [Theory]
    [InlineData(PixelFormat.D16_UNorm)]
    [InlineData(PixelFormat.D32_Float)]
    public void DepthOnlyFormatsRoundTrip(PixelFormat format)
    {
        PerformTest(game =>
        {
            // Depth values in [0, 1]: Vulkan leaves a copy of others into a float depth undefined
            RoundTrip(game, TextureDescription.New2D(37, 21, mipCount: 2, format, TextureFlags.DepthStencil | TextureFlags.ShaderResource),
                      format == PixelFormat.D32_Float ? RandomDepths : RandomBytes);
        });
    }

    [Theory]
    [InlineData(PixelFormat.D16_UNorm)]
    [InlineData(PixelFormat.D32_Float)]
    public void DepthOnlyFormatsSetAndReadBack(PixelFormat format)
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            using var texture = Texture.New2D(game.GraphicsDevice, 37, 21, format, TextureFlags.DepthStencil | TextureFlags.ShaderResource);
            var size = (int) texture.GetCopyableFootprint(0).TightSize;
            var texels = format == PixelFormat.D32_Float ? RandomDepths(size, seed: 9) : RandomBytes(size, seed: 9);

            texture.SetData(commandList, texels);
            Assert.Equal(texels, texture.ReadBack<byte>(commandList).Wait());
        });
    }

    [Fact]
    public void AReadWriteBufferIsNotACopySource()
    {
        PerformTest(game =>
        {
            using var texture = Texture.New2D(game.GraphicsDevice, 4, 4, PixelFormat.R8G8B8A8_UNorm);
            var footprint = texture.GetCopyableFootprint(0);
            using var buffer = Buffer.Readback.New(game.GraphicsDevice, (int) footprint.Size);

            Assert.Throws<ArgumentException>(() => game.GraphicsContext.CommandList.CopyBufferToTexture(buffer, 0, texture, 0));
        });
    }

    [Fact]
    public void AnOffsetTheFormatDoesNotAcceptOrTexelsPastTheBufferThrow()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            using var texture = Texture.New2D(game.GraphicsDevice, 8, 8, PixelFormat.R8G8B8A8_UNorm);
            using var buffer = Buffer.Readback.New(game.GraphicsDevice, (int) texture.GetCopyableFootprint(0).Size);
            var alignment = game.GraphicsDevice.Features.TextureCopyPlacementAlignment;

            Assert.Throws<ArgumentException>(() => commandList.CopyTextureToBuffer(texture, 0, buffer, bufferOffset: 2));
            Assert.Throws<ArgumentException>(() => commandList.CopyTextureToBuffer(texture, 0, buffer, bufferOffset: alignment));
        });
    }

    [Fact]
    public void CopiesIntoOneBufferLandInTheOrderTheyWereRecorded()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            var first = RandomBytes(8 * 8 * 4, seed: 1);
            var second = RandomBytes(8 * 8 * 4, seed: 2);
            using var firstTexture = Texture.New2D(device, 8, 8, PixelFormat.R8G8B8A8_UNorm, first);
            using var secondTexture = Texture.New2D(device, 8, 8, PixelFormat.R8G8B8A8_UNorm, second);

            var footprint = firstTexture.GetCopyableFootprint(0);
            var secondFootprint = firstTexture.GetCopyableFootprint(0, footprint.Offset + footprint.Size);
            var size = (int) (secondFootprint.Offset + secondFootprint.Size);
            var overwrite = Enumerable.Repeat((byte) 0xAB, 16).ToArray();
            using var overwriteSource = Buffer.New(device, overwrite, BufferFlags.VertexBuffer, CpuAccess.None);
            using var buffer = Buffer.Readback.New(device, size);

            // On Direct3D 11 both texture copies wait in staging Textures: the buffer copy after them writes last
            commandList.CopyTextureToBuffer(firstTexture, 0, buffer, footprint.Offset);
            commandList.CopyTextureToBuffer(secondTexture, 0, buffer, secondFootprint.Offset);
            commandList.CopyRegion(overwriteSource, 0, new ResourceRegion(0, 0, 0, 16, 1, 1), buffer, 0, dstX: (int) footprint.Offset);

            var bytes = buffer.ReadBack<byte>(commandList).Wait();
            Assert.Equal(overwrite, bytes.AsSpan((int) footprint.Offset, 16).ToArray());
            Assert.Equal(first.AsSpan(16).ToArray(), ReadTight(bytes, footprint).AsSpan(16).ToArray());
            Assert.Equal(second, ReadTight(bytes, secondFootprint));
        });
    }

    [SkippableFact]
    public void Direct3D11CopiesATextureOnlyIntoAReadWriteBuffer()
    {
        PerformTest(game =>
        {
            Skip.If(GraphicsDevice.Platform != GraphicsPlatform.Direct3D11, "The other APIs copy into any Buffer.");

            using var texture = Texture.New2D(game.GraphicsDevice, 4, 4, PixelFormat.R8G8B8A8_UNorm);
            using var buffer = Buffer.New(game.GraphicsDevice, 256, BufferFlags.VertexBuffer, CpuAccess.None);

            Assert.Throws<NotSupportedException>(() => game.GraphicsContext.CommandList.CopyTextureToBuffer(texture, 0, buffer, 0));
        });
    }

    [Fact]
    public void ReadBackReadsASubresourceThroughABuffer()
    {
        PerformTest(game =>
        {
            var data = RandomBytes(13 * 7 * 4, seed: 5);
            using var texture = Texture.New2D(game.GraphicsDevice, 13, 7, mipCount: 1, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource, arraySize: 2);
            texture.SetData(game.GraphicsContext.CommandList, data, arrayIndex: 1);

            Assert.Equal(data, texture.ReadBack<byte>(game.GraphicsContext.CommandList, arrayIndex: 1).Wait());

            var texels = new byte[data.Length];
            texture.ReadBack<byte>(game.GraphicsContext.CommandList, arrayIndex: 1).Wait(texels);
            Assert.Equal(data, texels);
        });
    }

    [Fact]
    public void ReadBackImageReadsTheDepthSlicesOfA3DTexture()
    {
        PerformTest(game =>
        {
            var data = RandomBytes(6 * 5 * 3 * 4, seed: 7);
            using var texture = Texture.New3D(game.GraphicsDevice, 6, 5, 3, PixelFormat.R8G8B8A8_UNorm, data);

            using var image = texture.ReadBackImage(game.GraphicsContext.CommandList).Wait();

            for (int slice = 0; slice < 3; slice++)
                Assert.Equal(data.AsSpan(slice * 6 * 5 * 4, 6 * 5 * 4).ToArray(), image.PixelBuffer[0, slice, 0].GetPixels<byte>());
        });
    }

    [Fact]
    public void ReadBackImageOfAViewReadsItsWholeTexture()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;
            var first = RandomBytes(4 * 4 * 4, seed: 8);
            var second = RandomBytes(4 * 4 * 4, seed: 9);
            using var texture = Texture.New2D(game.GraphicsDevice, 4, 4, mipCount: 1, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource, arraySize: 2);
            texture.SetData(commandList, first, arrayIndex: 0);
            texture.SetData(commandList, second, arrayIndex: 1);
            using var view = texture.ToTextureView(ViewType.Single, arraySlice: 1, mipLevel: 0);

            using var image = view.ReadBackImage(commandList).Wait();

            Assert.Equal(2, image.Description.ArraySize);
            Assert.Equal(first, image.PixelBuffer[0, 0].GetPixels<byte>());
            Assert.Equal(second, image.PixelBuffer[1, 0].GetPixels<byte>());
        });
    }

    [Fact]
    public void DepthStencilAndMultisampledTexturesSayWhyTheyCantBeReadBack()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;

            using var depth = Texture.New2D(device, 4, 4, PixelFormat.D24_UNorm_S8_UInt, TextureFlags.DepthStencil);
            Assert.Contains("not supported yet", Assert.Throws<NotSupportedException>(() => depth.ReadBack<uint>(commandList).Wait()).Message);
            Assert.Contains("not supported yet", Assert.Throws<NotSupportedException>(() => depth.ReadBackImage(commandList)).Message);

            var description = TextureDescription.New2D(4, 4, mipCount: 1, PixelFormat.R8G8B8A8_UNorm, TextureFlags.RenderTarget, multisampleCount: MultisampleCount.X4);
            using var multisampled = Texture.New(device, description);
            Assert.Contains("CopyMultisample", Assert.Throws<NotSupportedException>(() => multisampled.ReadBack<byte>(commandList).Wait()).Message);
            Assert.Contains("CopyMultisample", Assert.Throws<NotSupportedException>(() => multisampled.ReadBackImage(commandList)).Message);

            using var readback = new TextureReadback(device);
            Assert.Throws<NotSupportedException>(() => readback.Copy(commandList, multisampled));
            Assert.Throws<NotSupportedException>(() => readback.Copy(commandList, depth));
        });
    }

    /// <summary>
    ///   Copies random texels into every subresource of a new Texture from a Buffer, then out of it into a Read
    ///   Buffer, and checks them; checks the copy out on a Texture created with the same texels too.
    /// </summary>
    private static void RoundTrip(GameTestBase game, TextureDescription description, Func<int, int, byte[]> randomTexels = null)
    {
        var device = game.GraphicsDevice;
        var commandList = game.GraphicsContext.CommandList;
        randomTexels ??= RandomBytes;

        using var texture = Texture.New(device, description);
        var footprints = new TextureFootprint[texture.MipLevelCount * texture.ArraySize];
        var size = texture.GetCopyableFootprints(0, footprints);
        var texels = footprints.Select((footprint, i) => randomTexels((int) footprint.TightSize, i)).ToArray();

        // Out of a Texture created with the texels: the copy out alone
        var handles = texels.Select(data => GCHandle.Alloc(data, GCHandleType.Pinned)).ToArray();
        try
        {
            var boxes = footprints.Select((footprint, i) => new DataBox(handles[i].AddrOfPinnedObject(), footprint.RowSize, footprint.RowSize * footprint.RowCount)).ToArray();
            using var created = Texture.New(device, description, boxes);
            Assert.Equal(texels, CopyOut(created));
        }
        finally
        {
            foreach (var handle in handles)
                handle.Free();
        }

        // Into the empty Texture from a GPU Buffer, then out: the copy in
        var packed = new byte[size];
        for (int i = 0; i < footprints.Length; i++)
            WriteTight(packed, footprints[i], texels[i]);
        using var source = Buffer.New(device, packed, BufferFlags.VertexBuffer, CpuAccess.None);
        if (GraphicsDevice.Platform == GraphicsPlatform.Direct3D11)
        {
            // Direct3D 11 copies only transient memory, still on the CPU, into a Texture
            Assert.Throws<NotSupportedException>(() => commandList.CopyBufferToTexture(source, 0, texture, 0));
            var allocation = commandList.AllocateTransient(checked((int) size), alignment: device.Features.TextureCopyPlacementAlignment);
            packed.CopyTo(allocation.AsSpan<byte>());
            for (int i = 0; i < footprints.Length; i++)
            {
                var placed = footprints[i] with { Offset = allocation.Offset + footprints[i].Offset };
                Assert.Equal(placed, commandList.CopyBufferToTexture(allocation.Buffer, placed.Offset, texture, i));
            }
        }
        else
        {
            for (int i = 0; i < footprints.Length; i++)
                Assert.Equal(footprints[i], commandList.CopyBufferToTexture(source, footprints[i].Offset, texture, i));
        }
        Assert.Equal(texels, CopyOut(texture));

        byte[][] CopyOut(Texture from)
        {
            using var readback = Buffer.Readback.New(device, (int) size);
            for (int i = 0; i < footprints.Length; i++)
                commandList.CopyTextureToBuffer(from, i, readback, footprints[i].Offset);
            var bytes = readback.ReadBack<byte>(commandList).Wait();
            return footprints.Select(footprint => ReadTight(bytes, footprint)).ToArray();
        }
    }

    internal static byte[] ReadTight(byte[] buffer, TextureFootprint footprint)
    {
        var tight = new byte[footprint.TightSize];
        for (int slice = 0, written = 0; slice < footprint.Depth; slice++)
        {
            for (int row = 0; row < footprint.RowCount; row++, written += footprint.RowSize)
                buffer.AsSpan((int) (footprint.Offset + slice * footprint.SlicePitch + row * footprint.RowPitch), footprint.RowSize).CopyTo(tight.AsSpan(written));
        }
        return tight;
    }

    private static void WriteTight(byte[] buffer, TextureFootprint footprint, byte[] tight)
    {
        for (int slice = 0, read = 0; slice < footprint.Depth; slice++)
        {
            for (int row = 0; row < footprint.RowCount; row++, read += footprint.RowSize)
                tight.AsSpan(read, footprint.RowSize).CopyTo(buffer.AsSpan((int) (footprint.Offset + slice * footprint.SlicePitch + row * footprint.RowPitch)));
        }
    }

    internal static byte[] RandomBytes(int count, int seed)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[] RandomDepths(int count, int seed)
    {
        var random = new Random(seed);
        var depths = Enumerable.Range(0, count / sizeof(float)).Select(_ => random.NextSingle()).ToArray();
        return MemoryMarshal.AsBytes(depths.AsSpan()).ToArray();
    }
}
