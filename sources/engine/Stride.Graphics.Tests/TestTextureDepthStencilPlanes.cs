// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;

using Xunit;

using Stride.Graphics.Regression;

using static Stride.Graphics.Tests.TestTextureBufferCopies;

namespace Stride.Graphics.Tests;

/// <summary>
///   The depth and the stencil of a depth-stencil Texture with a stencil go to and from Buffers one plane at a time, the
///   same on every API: 32 bits of depth per texel (the high 8 bits undefined for D24S8) and 8 bits of stencil.
/// </summary>
public class TestTextureDepthStencilPlanes : GraphicTestGameBase
{
    private const int Width = 8, Height = 4;

    [SkippableTheory]
    [InlineData(PixelFormat.D24_UNorm_S8_UInt)]
    [InlineData(PixelFormat.D32_Float_S8X24_UInt)]
    public void ClearedPlanesReadBackSeparately(PixelFormat format)
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features[format].FormatSupport.HasFlag(FormatSupport.DepthStencil), $"{format} depth-stencil Textures are not supported.");

            using var texture = Texture.New2D(device, Width, Height, format, TextureFlags.DepthStencil);
            commandList.Clear(texture, DepthStencilClearOptions.DepthBuffer | DepthStencilClearOptions.Stencil, depth: 0.25f, stencil: 0x5A);

            var depth = texture.ReadBack<uint>(commandList, plane: TexturePlane.Depth).Wait();
            var stencil = texture.ReadBack<byte>(commandList, plane: TexturePlane.Stencil).Wait();
            Assert.Equal(Width * Height, depth.Length);
            Assert.All(stencil, value => Assert.Equal(0x5A, value));
            Assert.All(depth, value => Assert.Equal(0.25f, Depth(format, value), precision: 5));

            // The footprints say the format of each plane, and a TextureReadback reads one
            Assert.Equal(format == PixelFormat.D24_UNorm_S8_UInt ? PixelFormat.R24_UNorm_X8_Typeless : PixelFormat.R32_Float,
                         texture.GetCopyableFootprint(0, plane: TexturePlane.Depth).Format);
            using var readback = new TextureReadback(device);
            readback.Copy(commandList, texture, plane: TexturePlane.Stencil);
            Assert.Equal(PixelFormat.R8_UInt, readback.Footprint.Format);
            var read = new byte[readback.Footprint.TightSize];
            readback.Wait(commandList);
            Assert.True(readback.TryGetData<byte>(read));
            Assert.Equal(stencil, read);

            // A plane is needed, a box and an Image are not supported, and SetData says to write each plane from a Buffer
            Assert.Contains(nameof(TexturePlane), Assert.Throws<ArgumentException>(() => texture.ReadBack<uint>(commandList).Wait()).Message);
            Assert.Throws<NotSupportedException>(() => texture.GetCopyableFootprint(0, new ResourceRegion(0, 0, 0, 4, 4, 1), plane: TexturePlane.Depth));
            Assert.Throws<NotSupportedException>(() => texture.ReadBackImage(commandList));
            Assert.Contains(nameof(CommandList.CopyBufferToTexture), Assert.Throws<NotSupportedException>(() => texture.SetData(commandList, depth)).Message);
        });
    }

    [SkippableTheory]
    [InlineData(PixelFormat.D24_UNorm_S8_UInt)]
    [InlineData(PixelFormat.D32_Float_S8X24_UInt)]
    public void EachPlaneIsWrittenFromABuffer(PixelFormat format)
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features[format].FormatSupport.HasFlag(FormatSupport.DepthStencil), $"{format} depth-stencil Textures are not supported.");

            using var texture = Texture.New2D(device, Width, Height, format, TextureFlags.DepthStencil);
            commandList.Clear(texture, DepthStencilClearOptions.DepthBuffer | DepthStencilClearOptions.Stencil, depth: 1, stencil: 0);

            var stencil = RandomBytes(Width * Height, seed: 50);
            var random = new Random(51);
            var depth = Enumerable.Range(0, Width * Height).Select(_ => format == PixelFormat.D24_UNorm_S8_UInt
                ? (uint) random.Next(0, 0x1000000)
                : BitConverter.SingleToUInt32Bits(random.NextSingle())).ToArray();

            Write(TexturePlane.Stencil, stencil);
            Write(TexturePlane.Depth, MemoryMarshal(depth));

            Assert.Equal(stencil, texture.ReadBack<byte>(commandList, plane: TexturePlane.Stencil).Wait());
            var mask = format == PixelFormat.D24_UNorm_S8_UInt ? 0x00FFFFFFu : 0xFFFFFFFFu;
            Assert.Equal(depth, texture.ReadBack<uint>(commandList, plane: TexturePlane.Depth).Wait().Select(value => value & mask).ToArray());

            // From transient memory, as a frame would upload it
            void Write(TexturePlane plane, byte[] texels)
            {
                var footprint = texture.GetCopyableFootprint(0, plane: plane);
                var allocation = commandList.AllocateTransient(checked((int) footprint.Size), device.Features.TextureCopyPlacementAlignment);
                var placed = texture.GetCopyableFootprint(0, allocation.Offset, plane);
                var memory = allocation.AsSpan<byte>();
                for (int row = 0; row < placed.RowCount; row++)
                    texels.AsSpan(row * placed.RowSize, placed.RowSize).CopyTo(memory[(row * placed.RowPitch)..]);
                commandList.CopyBufferToTexture(allocation.Buffer, placed.Offset, texture, 0, plane: plane);
            }
        });
    }

    [SkippableTheory]
    [InlineData(PixelFormat.D24_UNorm_S8_UInt)]
    [InlineData(PixelFormat.D32_Float_S8X24_UInt)]
    public void ThePlanesOfALaterSubresourceAreCopiedAlone(PixelFormat format)
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            Skip.IfNot(device.Features[format].FormatSupport.HasFlag(FormatSupport.DepthStencil), $"{format} depth-stencil Textures are not supported.");

            // Subresource 3: array slice 1, mip-level 1, of 4 x 2 texels
            using var texture = Texture.New2D(device, Width, Height, mipCount: 2, format, TextureFlags.DepthStencil, arraySize: 2);
            commandList.Clear(texture, DepthStencilClearOptions.DepthBuffer | DepthStencilClearOptions.Stencil, depth: 0.25f, stencil: 0x5A);
            const int Subresource = 3, TexelCount = 4 * 2;

            var stencil = RandomBytes(TexelCount, seed: 60);
            var depth = Enumerable.Range(0, TexelCount).Select(i => format == PixelFormat.D24_UNorm_S8_UInt ? (uint) (i * 0x10101 + 7) : BitConverter.SingleToUInt32Bits(i / 16f)).ToArray();
            foreach (var (plane, texels) in new[] { (TexturePlane.Stencil, stencil), (TexturePlane.Depth, MemoryMarshal(depth)) })
            {
                var size = checked((int) texture.GetCopyableFootprint(Subresource, plane: plane).Size);
                var allocation = commandList.AllocateTransient(size, alignment: device.Features.TextureCopyPlacementAlignment);
                var footprint = texture.GetCopyableFootprint(Subresource, allocation.Offset, plane);
                var memory = allocation.AsSpan<byte>();
                for (int row = 0; row < footprint.RowCount; row++)
                    texels.AsSpan(row * footprint.RowSize, footprint.RowSize).CopyTo(memory[(row * footprint.RowPitch)..]);
                Assert.Equal(footprint, commandList.CopyBufferToTexture(allocation.Buffer, footprint.Offset, texture, Subresource, plane: plane));
            }

            Assert.Equal(stencil, texture.ReadBack<byte>(commandList, arrayIndex: 1, mipLevel: 1, plane: TexturePlane.Stencil).Wait());
            var mask = format == PixelFormat.D24_UNorm_S8_UInt ? 0x00FFFFFFu : 0xFFFFFFFFu;
            Assert.Equal(depth, texture.ReadBack<uint>(commandList, arrayIndex: 1, mipLevel: 1, plane: TexturePlane.Depth).Wait().Select(value => value & mask).ToArray());

            // The first subresource keeps what the clear wrote, and a TextureReadback reads the stencil of the later one
            Assert.All(texture.ReadBack<byte>(commandList, plane: TexturePlane.Stencil).Wait(), value => Assert.Equal(0x5A, value));
            Assert.All(texture.ReadBack<uint>(commandList, plane: TexturePlane.Depth).Wait(), value => Assert.Equal(0.25f, Depth(format, value), precision: 5));
            using var readback = new TextureReadback(device);
            readback.Copy(commandList, texture, Subresource, plane: TexturePlane.Stencil);
            var read = new byte[TexelCount];
            readback.Wait(commandList);
            Assert.True(readback.TryGetData<byte>(read));
            Assert.Equal(stencil, read);
        });
    }

    [Fact]
    public void APlaneTheFormatDoesNotHaveThrowsWithARegionToo()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;
            using var texture = Texture.New2D(device, Width, Height, PixelFormat.R8G8B8A8_UNorm);
            var region = new ResourceRegion(0, 0, 0, 4, 2, 1);
            var footprint = texture.GetCopyableFootprint(0, region);
            using var buffer = Buffer.Readback.New(device, (int) footprint.Size);
            using var source = Buffer.New(device, (int) footprint.Size, BufferFlags.None, CpuAccess.None);
            using var readback = new TextureReadback(device);

            Assert.Throws<ArgumentException>(() => texture.GetCopyableFootprint(0, region, plane: TexturePlane.Stencil));
            Assert.Throws<ArgumentException>(() => commandList.CopyTextureToBuffer(texture, 0, buffer, 0, region, TexturePlane.Stencil));
            Assert.Throws<ArgumentException>(() => commandList.CopyBufferToTexture(source, 0, texture, 0, region, TexturePlane.Depth));
            Assert.Throws<ArgumentException>(() => readback.Copy(commandList, texture, 0, region, TexturePlane.Stencil));
        });
    }

    private static float Depth(PixelFormat format, uint value)
        => format == PixelFormat.D24_UNorm_S8_UInt ? (value & 0x00FFFFFF) / (float) 0x00FFFFFF : BitConverter.UInt32BitsToSingle(value);

    private static byte[] MemoryMarshal(uint[] values) => System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
