// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Stride.Graphics;
using Stride.TextureConverter.Requests;
using Stride.TextureConverter.TexLibraries;
using Xunit;

namespace Stride.TextureConverter.Tests
{
    public class TiffTexLibTests
    {
        private const ushort MinIsBlack = 1, Rgb = 2;
        private const ushort UnsignedInteger = 1, FloatingPoint = 3;

        [Theory]
        [InlineData(".tif")]
        [InlineData(".tiff")]
        public unsafe void TextureToolLoadsSixteenBitRgbTiff(string extension)
        {
            Assert.False(new DxtTexLib().CanHandleRequest(PixelFormat.None, new FileLoadingRequest("texture" + extension, false)));

            var path = Path.Combine(Path.GetTempPath(), $"stride-{Guid.NewGuid():N}{extension}");
            try
            {
                File.Copy(Path.Combine(AppContext.BaseDirectory, "InputImages", "TiffImage.tif"), path);
                using var tool = new TextureTool();
                using var image = tool.Load(path, false);
                Assert.Contains(image.LibraryData.Keys, library => library is TiffTexLib);
                Assert.Equal(PixelFormat.R16G16B16A16_UNorm, image.Format);
                Assert.Equal((256, 256, 2048), (image.Width, image.Height, image.RowPitch));
                Assert.Equal(0, image.OriginalAlphaDepth);
                // The pixels the Windows Imaging Component gives for this file.
                var hash = SHA256.HashData(new ReadOnlySpan<byte>((void*)image.Data, image.DataSize));
                Assert.Equal("6A11FD51C4C7B7E14944166BDDAC1B0078F51DC689208698F4A082273A1EA2AE", Convert.ToHexString(hash));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void LoadsSixteenBitGrayAsR16()
        {
            var file = WriteTiff(bigEndian: true, width: 3, height: 2, bitsPerSample: 16, samplesPerPixel: 1, MinIsBlack, UnsignedInteger,
                [Samples(true, (ushort)0x0102, (ushort)0x8000, (ushort)0xffff, (ushort)0, (ushort)0x1234, (ushort)0xabcd)]);

            Load(file, image =>
            {
                Assert.Equal(PixelFormat.R16_UNorm, image.Format);
                Assert.Equal(0, image.OriginalAlphaDepth);
                Assert.Equal(new ushort[] { 0x0102, 0x8000, 0xffff, 0, 0x1234, 0xabcd }, Pixels<ushort>(image));
            });
        }

        [Fact]
        public void LoadsHalfFloatRgbAsHalfRgba()
        {
            // An uncompressed RGB TIFF of half floats, as heightmap tools write them.
            var values = new[] { (Half)0.5f, (Half)0.25f, (Half)(-1f), (Half)1000f, (Half)0.125f, (Half)2f };
            var file = WriteTiff(bigEndian: false, width: 2, height: 1, bitsPerSample: 16, samplesPerPixel: 3, Rgb, FloatingPoint, [Samples(false, values)]);

            Load(file, image =>
            {
                Assert.Equal(PixelFormat.R16G16B16A16_Float, image.Format);
                Assert.Equal(0, image.OriginalAlphaDepth);
                Assert.Equal(new[] { values[0], values[1], values[2], Half.One, values[3], values[4], values[5], Half.One }, Pixels<Half>(image));
            });
        }

        [Fact]
        public void HalfFloatTiffConvertsToR32Float()
        {
            var values = Enumerable.Range(0, 4 * 4 * 3).Select(i => (Half)(i * 0.25f)).ToArray();
            var file = WriteTiff(bigEndian: false, width: 4, height: 4, bitsPerSample: 16, samplesPerPixel: 3, Rgb, FloatingPoint, [Samples(false, values)]);

            var path = WriteTemporary(file);
            try
            {
                using var tool = new TextureTool();
                using var image = tool.Load(path, false);
                using var copy = (TexImage)image.Clone(true);
                Assert.NotEqual(image.Data, copy.Data);

                tool.Convert(copy, PixelFormat.R32_Float);
                copy.Update();
                Assert.Equal(PixelFormat.R32_Float, copy.Format);
                Assert.Equal(Enumerable.Range(0, 16).Select(i => i * 0.75f), Pixels<float>(copy));
                Assert.Equal(values[3], Pixels<Half>(image)[4]);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void LoadsFloatGrayAsR32()
        {
            var file = WriteTiff(bigEndian: true, width: 2, height: 1, bitsPerSample: 32, samplesPerPixel: 1, MinIsBlack, FloatingPoint, [Samples(true, 3.5f, -0.25f)]);

            Load(file, image =>
            {
                Assert.Equal(PixelFormat.R32_Float, image.Format);
                Assert.Equal(new[] { 3.5f, -0.25f }, Pixels<float>(image));
            });
        }

        [Fact]
        public void LoadsPlanarRgbaWithStraightAlpha()
        {
            // One plane per sample, and an unassociated alpha, which stays as it is.
            byte[][] planes = [[0x10, 0x20], [0x30, 0x40], [0x50, 0x60], [0x80, 0xff]];
            var file = WriteTiff(bigEndian: false, width: 2, height: 1, bitsPerSample: 8, samplesPerPixel: 4, Rgb, UnsignedInteger, planes, planarConfig: 2, extraSample: 2);

            Load(file, image =>
            {
                Assert.Equal(PixelFormat.R8G8B8A8_UNorm, image.Format);
                Assert.Equal(8, image.OriginalAlphaDepth);
                Assert.Equal(new byte[] { 0x10, 0x30, 0x50, 0x80, 0x20, 0x40, 0x60, 0xff }, Pixels<byte>(image));
            });
        }

        [Fact]
        public void LoadsTiledSixteenBitRgb()
        {
            // 17 x 2 pixels in two tiles of 16 x 16: the second tile holds one column.
            const int width = 17, height = 2, tileSize = 16;
            var tiles = new ushort[2][];
            for (int tile = 0; tile < 2; tile++)
            {
                tiles[tile] = new ushort[tileSize * tileSize * 3];
                for (int y = 0; y < height; y++)
                for (int x = 0; x < tileSize && tile * tileSize + x < width; x++)
                for (int c = 0; c < 3; c++)
                    tiles[tile][(y * tileSize + x) * 3 + c] = (ushort)(((tile * tileSize + x) << 8) | (y << 4) | c);
            }
            var file = WriteTiff(bigEndian: false, width, height, bitsPerSample: 16, samplesPerPixel: 3, Rgb, UnsignedInteger,
                tiles.Select(tile => Samples(false, tile)).ToArray(), tileSize: tileSize);

            Load(file, image =>
            {
                Assert.Equal(PixelFormat.R16G16B16A16_UNorm, image.Format);
                var pixels = Pixels<ushort>(image);
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    Assert.Equal(new ushort[] { (ushort)((x << 8) | (y << 4)), (ushort)((x << 8) | (y << 4) | 1), (ushort)((x << 8) | (y << 4) | 2), 0xffff },
                        pixels.AsSpan((y * width + x) * 4, 4).ToArray());
            });
        }

        [Fact]
        public void LoadsBilevelAsRgba8()
        {
            var file = WriteTiff(bigEndian: false, width: 4, height: 1, bitsPerSample: 1, samplesPerPixel: 1, MinIsBlack, UnsignedInteger, [[0b1010_0000]]);

            Load(file, image =>
            {
                Assert.Equal(PixelFormat.R8G8B8A8_UNorm, image.Format);
                Assert.Equal(0, image.OriginalAlphaDepth);
                Assert.Equal(new byte[] { 255, 255, 255, 255, 0, 0, 0, 255, 255, 255, 255, 255, 0, 0, 0, 255 }, Pixels<byte>(image));
            });
        }

        [Fact]
        public void ReportsInvalidFiles()
        {
            var path = WriteTemporary([0x49, 0x49, 42, 0, 0xff, 0xff, 0, 0]);
            try
            {
                using var tool = new TextureTool();
                var exception = Assert.Throws<TextureToolsException>(() => tool.Load(path, false));
                Assert.Contains(path, exception.Message);
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static void Load(byte[] file, Action<TexImage> check)
        {
            var path = WriteTemporary(file);
            try
            {
                using var tool = new TextureTool();
                using var image = tool.Load(path, false);
                Assert.Contains(image.LibraryData.Keys, library => library is TiffTexLib);
                check(image);
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static string WriteTemporary(byte[] file)
        {
            var path = Path.Combine(Path.GetTempPath(), $"stride-{Guid.NewGuid():N}.tif");
            File.WriteAllBytes(path, file);
            return path;
        }

        private static unsafe T[] Pixels<T>(TexImage image) where T : unmanaged
            => new ReadOnlySpan<T>((void*)image.Data, image.DataSize / sizeof(T)).ToArray();

        private static byte[] Samples(bool bigEndian, params ushort[] values)
            => values.SelectMany(value => Bytes(bigEndian, value, BinaryPrimitives.WriteUInt16BigEndian, BinaryPrimitives.WriteUInt16LittleEndian, 2)).ToArray();

        private static byte[] Samples(bool bigEndian, params Half[] values)
            => values.SelectMany(value => Bytes(bigEndian, value, BinaryPrimitives.WriteHalfBigEndian, BinaryPrimitives.WriteHalfLittleEndian, 2)).ToArray();

        private static byte[] Samples(bool bigEndian, params float[] values)
            => values.SelectMany(value => Bytes(bigEndian, value, BinaryPrimitives.WriteSingleBigEndian, BinaryPrimitives.WriteSingleLittleEndian, 4)).ToArray();

        private delegate void Writer<T>(Span<byte> destination, T value);

        private static byte[] Bytes<T>(bool bigEndian, T value, Writer<T> writeBigEndian, Writer<T> writeLittleEndian, int size)
        {
            var bytes = new byte[size];
            (bigEndian ? writeBigEndian : writeLittleEndian)(bytes, value);
            return bytes;
        }

        // Writes an uncompressed TIFF: one strip per plane, or the given tiles.
        private static byte[] WriteTiff(bool bigEndian, int width, int height, int bitsPerSample, int samplesPerPixel, ushort photometric, ushort sampleFormat,
            byte[][] blocks, int planarConfig = 1, int tileSize = 0, int extraSample = -1)
        {
            const ushort Short = 3, Long = 4;
            var entries = new SortedDictionary<ushort, (ushort Type, uint[] Values)>
            {
                [256] = (Long, [(uint)width]),
                [257] = (Long, [(uint)height]),
                [258] = (Short, Enumerable.Repeat((uint)bitsPerSample, samplesPerPixel).ToArray()),
                [259] = (Short, [1]),
                [262] = (Short, [photometric]),
                [277] = (Short, [(uint)samplesPerPixel]),
                [284] = (Short, [(uint)planarConfig]),
                [339] = (Short, Enumerable.Repeat((uint)sampleFormat, samplesPerPixel).ToArray()),
            };
            if (extraSample >= 0)
                entries[338] = (Short, [(uint)extraSample]);

            var offsets = new uint[blocks.Length];
            uint position = 8;
            for (int i = 0; i < blocks.Length; i++)
            {
                offsets[i] = position;
                position += (uint)blocks[i].Length;
            }
            var counts = blocks.Select(block => (uint)block.Length).ToArray();
            if (tileSize > 0)
            {
                entries[322] = (Long, [(uint)tileSize]);
                entries[323] = (Long, [(uint)tileSize]);
                entries[324] = (Long, offsets);
                entries[325] = (Long, counts);
            }
            else
            {
                entries[273] = (Long, offsets);
                entries[278] = (Long, [(uint)height]);
                entries[279] = (Long, counts);
            }

            var file = new List<byte>();
            void Write16(uint value) { var bytes = new byte[2]; if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)value); else BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value); file.AddRange(bytes); }
            void Write32(uint value) { var bytes = new byte[4]; if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(bytes, value); else BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); file.AddRange(bytes); }
            void WriteValue(ushort type, uint value) { if (type == Short) Write16(value); else Write32(value); }

            uint ifdOffset = (position + 1) & ~1u;
            file.AddRange(bigEndian ? "MM"u8.ToArray() : "II"u8.ToArray());
            Write16(42);
            Write32(ifdOffset);
            foreach (var block in blocks)
                file.AddRange(block);
            while (file.Count < ifdOffset)
                file.Add(0);

            uint overflowOffset = ifdOffset + 2 + 12 * (uint)entries.Count + 4;
            var overflow = new List<(ushort Type, uint[] Values)>();
            Write16((uint)entries.Count);
            foreach (var (tag, (type, values)) in entries)
            {
                Write16(tag);
                Write16(type);
                Write32((uint)values.Length);
                uint size = (uint)values.Length * (type == Short ? 2u : 4u);
                if (size <= 4)
                {
                    foreach (var value in values)
                        WriteValue(type, value);
                    for (uint padding = size; padding < 4; padding++)
                        file.Add(0);
                }
                else
                {
                    Write32(overflowOffset);
                    overflowOffset += size;
                    overflow.Add((type, values));
                }
            }
            Write32(0);
            foreach (var (type, values) in overflow)
                foreach (var value in values)
                    WriteValue(type, value);

            return file.ToArray();
        }
    }
}
