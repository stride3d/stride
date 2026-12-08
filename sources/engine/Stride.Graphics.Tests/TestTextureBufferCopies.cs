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

    [Fact]
    public void AReadWriteBufferIsNotACopySource()
    {
        PerformTest(game =>
        {
            using var texture = Texture.New2D(game.GraphicsDevice, 4, 4, PixelFormat.R8G8B8A8_UNorm);
            var footprint = texture.GetCopyableFootprint(0);
            using var buffer = Buffer.New(game.GraphicsDevice, (int) footprint.Size, BufferFlags.None, CpuAccess.Read);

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
            using var buffer = Buffer.New(game.GraphicsDevice, (int) texture.GetCopyableFootprint(0).Size, BufferFlags.None, CpuAccess.Read);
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
            using var buffer = Buffer.New(device, size, BufferFlags.None, CpuAccess.Read);

            // On Direct3D 11 both texture copies wait in staging Textures: the buffer copy after them writes last
            commandList.CopyTextureToBuffer(firstTexture, 0, buffer, footprint.Offset);
            commandList.CopyTextureToBuffer(secondTexture, 0, buffer, secondFootprint.Offset);
            commandList.CopyRegion(overwriteSource, 0, new ResourceRegion(0, 0, 0, 16, 1, 1), buffer, 0, dstX: (int) footprint.Offset);

            var bytes = buffer.GetData<byte>(commandList);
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
            using var readback = Buffer.New(device, (int) size, BufferFlags.None, CpuAccess.Read);
            for (int i = 0; i < footprints.Length; i++)
                commandList.CopyTextureToBuffer(from, i, readback, footprints[i].Offset);
            var bytes = readback.GetData<byte>(commandList);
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
