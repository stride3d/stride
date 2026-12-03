// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

using BitMiracle.LibTiff.Classic;

using Stride.Core.Diagnostics;
using Stride.Graphics;
using Stride.TextureConverter.Requests;

using TiffOrientation = BitMiracle.LibTiff.Classic.Orientation;

namespace Stride.TextureConverter.TexLibraries
{
    /// <summary>
    /// Per-image data held by <see cref="TiffTexLib"/>.
    /// </summary>
    internal class TiffTextureLibraryData : ITextureLibraryData
    {
        /// <summary>The pixel buffer allocated by the library, freed when the image is disposed.</summary>
        public IntPtr Data;
    }

    /// <summary>
    /// Loads TIFF files with LibTiff.Net, keeping 16-bit and floating-point samples.
    /// </summary>
    /// <remarks>
    /// Gray and RGB images keep their samples: 8 bits give RGBA8, 16 bits <see cref="PixelFormat.R16G16B16A16_UNorm"/>
    /// (<see cref="PixelFormat.R16_UNorm"/> for gray without alpha), half and single floats the float formats of the same size.
    /// Palette, bilevel, YCbCr, CMYK and Lab images give RGBA8. The orientation tag is ignored, as by the other image loaders.
    /// </remarks>
    internal class TiffTexLib : ITexLibrary
    {
        private static readonly Logger Log = GlobalLogger.GetLogger("TiffTexLib");

        static TiffTexLib()
        {
            Tiff.SetErrorHandler(new ThrowingErrorHandler());
        }

        public void Dispose() { }

        public void Dispose(TexImage image)
        {
            var libraryData = (TiffTextureLibraryData)image.LibraryData[this];
            if (libraryData.Data != IntPtr.Zero)
                Marshal.FreeHGlobal(libraryData.Data);
            libraryData.Data = IntPtr.Zero;
        }

        public bool SupportBGRAOrder() => true;

        public bool CanHandleRequest(TexImage image, IRequest request) => CanHandleRequest(image.Format, request);

        public bool CanHandleRequest(PixelFormat format, IRequest request)
            => request is FileLoadingRequest file && Path.GetExtension(file.FilePath).ToLowerInvariant() is ".tif" or ".tiff";

        // Loading is the only request of this library, so only TexImage.Clone gets here: the copy owns its new buffer.
        public void StartLibrary(TexImage image)
        {
            image.LibraryData[this] = new TiffTextureLibraryData { Data = image.Data };
        }

        public void EndLibrary(TexImage image) { }

        public void Execute(TexImage image, IRequest request)
        {
            if (request is not FileLoadingRequest loader)
            {
                Log.Error("TiffTexLib can't handle this request: " + request.Type);
                throw new TextureToolsException("TiffTexLib can't handle this request: " + request.Type);
            }

            Load(image, loader);
        }

        private void Load(TexImage image, FileLoadingRequest loader)
        {
            Log.Verbose("Loading " + loader.FilePath + " ...");

            DecodedImage decoded;
            try
            {
                using var stream = File.OpenRead(loader.FilePath);
                using var tiff = Tiff.ClientOpen(loader.FilePath, "r", stream, new TiffStream())
                    ?? throw new InvalidDataException("Not a TIFF file.");
                decoded = Decode(tiff, loader.LoadAsSRgb);
            }
            catch (Exception e) when (e is not TextureToolsException)
            {
                Log.Error("Loading file " + loader.FilePath + " failed: " + e.Message);
                throw new TextureToolsException("Loading file " + loader.FilePath + " failed: " + e.Message, e);
            }

            image.Width = decoded.Width;
            image.Height = decoded.Height;
            image.Depth = 1;
            image.Dimension = image.Height == 1 ? TexImage.TextureDimension.Texture1D : TexImage.TextureDimension.Texture2D;
            image.Format = decoded.Format;
            image.OriginalAlphaDepth = decoded.AlphaDepth;

            Tools.ComputePitch(image.Format, image.Width, image.Height, out int rowPitch, out int slicePitch);
            image.RowPitch = rowPitch;
            image.SlicePitch = slicePitch;
            image.DataSize = slicePitch;

            nint buffer = Marshal.AllocHGlobal(slicePitch);
            Marshal.Copy(decoded.Pixels, 0, buffer, slicePitch);

            image.Data = buffer;
            image.SubImageArray[0].Data = buffer;
            image.SubImageArray[0].DataSize = slicePitch;
            image.SubImageArray[0].Width = image.Width;
            image.SubImageArray[0].Height = image.Height;
            image.SubImageArray[0].RowPitch = rowPitch;
            image.SubImageArray[0].SlicePitch = slicePitch;

            image.LibraryData[this] = new TiffTextureLibraryData { Data = buffer };
            image.DisposingLibrary = this;
        }

        private static DecodedImage Decode(Tiff tiff, bool loadAsSRgb)
        {
            int width = tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
            int height = tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
            int bitsPerSample = tiff.GetFieldDefaulted(TiffTag.BITSPERSAMPLE)[0].ToInt();
            int samplesPerPixel = tiff.GetFieldDefaulted(TiffTag.SAMPLESPERPIXEL)[0].ToInt();
            var sampleFormat = (SampleFormat)tiff.GetFieldDefaulted(TiffTag.SAMPLEFORMAT)[0].ToInt();
            var photometric = (Photometric)tiff.GetField(TiffTag.PHOTOMETRIC)[0].ToInt();
            if (sampleFormat == SampleFormat.VOID)
                sampleFormat = SampleFormat.UINT;

            int colorChannels = photometric switch
            {
                Photometric.MINISBLACK or Photometric.MINISWHITE => 1,
                Photometric.RGB => 3,
                _ => 0,
            };
            bool hasAlpha = samplesPerPixel > colorChannels;
            bool singleChannel = colorChannels == 1 && !hasAlpha;
            var format = (bitsPerSample, sampleFormat) switch
            {
                (8, SampleFormat.UINT) => loadAsSRgb ? PixelFormat.R8G8B8A8_UNorm_SRgb : PixelFormat.R8G8B8A8_UNorm,
                (16, SampleFormat.UINT) => singleChannel ? PixelFormat.R16_UNorm : PixelFormat.R16G16B16A16_UNorm,
                (16, SampleFormat.IEEEFP) => singleChannel ? PixelFormat.R16_Float : PixelFormat.R16G16B16A16_Float,
                (32, SampleFormat.IEEEFP) => singleChannel ? PixelFormat.R32_Float : PixelFormat.R32G32B32A32_Float,
                _ => PixelFormat.None,
            };

            if (colorChannels == 0 || format == PixelFormat.None)
            {
                if (sampleFormat != SampleFormat.UINT)
                    throw new NotSupportedException($"{bitsPerSample}-bit samples of format {sampleFormat} are not supported in {photometric} images.");
                return DecodeRgba8(tiff, width, height, loadAsSRgb);
            }

            int sampleSize = bitsPerSample / 8;
            var samples = new byte[checked(width * height * samplesPerPixel * sampleSize)];
            ReadSamples(tiff, width, height, samplesPerPixel, sampleSize, samples);

            int targetChannels = format.SizeInBits / bitsPerSample;
            var pixels = new byte[checked(width * height * targetChannels * sampleSize)];
            bool invert = photometric == Photometric.MINISWHITE;
            switch (format)
            {
                case PixelFormat.R16_UNorm or PixelFormat.R16G16B16A16_UNorm:
                    Expand(samples, pixels, samplesPerPixel, colorChannels, targetChannels, invert, ushort.MaxValue);
                    break;
                case PixelFormat.R16_Float or PixelFormat.R16G16B16A16_Float:
                    Expand(samples, pixels, samplesPerPixel, colorChannels, targetChannels, invert, Half.One);
                    break;
                case PixelFormat.R32_Float or PixelFormat.R32G32B32A32_Float:
                    Expand(samples, pixels, samplesPerPixel, colorChannels, targetChannels, invert, 1.0f);
                    break;
                default:
                    Expand(samples, pixels, samplesPerPixel, colorChannels, targetChannels, invert, byte.MaxValue);
                    break;
            }

            return new DecodedImage(width, height, format, hasAlpha ? bitsPerSample : 0, pixels);
        }

        // LibTiff.Net premultiplies unassociated alpha here: only images that are not gray or RGB take this path.
        private static DecodedImage DecodeRgba8(Tiff tiff, int width, int height, bool loadAsSRgb)
        {
            // Asking for the orientation of the file keeps its rows in file order.
            var orientation = (TiffOrientation)tiff.GetFieldDefaulted(TiffTag.ORIENTATION)[0].ToInt();
            var raster = new int[checked(width * height)];
            if (!tiff.ReadRGBAImageOriented(width, height, raster, orientation, true))
                throw new InvalidDataException("The image cannot be converted to RGBA.");

            int extraSamples = tiff.GetFieldDefaulted(TiffTag.EXTRASAMPLES)[0].ToInt();
            var format = loadAsSRgb ? PixelFormat.R8G8B8A8_UNorm_SRgb : PixelFormat.R8G8B8A8_UNorm;
            return new DecodedImage(width, height, format, extraSamples > 0 ? 8 : 0, MemoryMarshal.AsBytes(raster.AsSpan()).ToArray());
        }

        // Reads every sample of the image, from strips or tiles, contiguous or one plane per sample, into interleaved pixels.
        private static void ReadSamples(Tiff tiff, int width, int height, int samplesPerPixel, int sampleSize, Span<byte> pixels)
        {
            bool separatePlanes = (PlanarConfig)tiff.GetFieldDefaulted(TiffTag.PLANARCONFIG)[0].ToInt() == PlanarConfig.SEPARATE;
            int planeCount = separatePlanes ? samplesPerPixel : 1;
            int pixelSize = samplesPerPixel * sampleSize;
            int planePixelSize = separatePlanes ? sampleSize : pixelSize;

            if (tiff.IsTiled())
            {
                int tileWidth = tiff.GetField(TiffTag.TILEWIDTH)[0].ToInt();
                int tileHeight = tiff.GetField(TiffTag.TILELENGTH)[0].ToInt();
                var tile = new byte[tiff.TileSize()];
                for (short plane = 0; plane < planeCount; plane++)
                for (int tileY = 0; tileY < height; tileY += tileHeight)
                for (int tileX = 0; tileX < width; tileX += tileWidth)
                {
                    if (tiff.ReadTile(tile, 0, tileX, tileY, 0, plane) < 0)
                        throw new InvalidDataException($"The tile at ({tileX}, {tileY}) cannot be read.");

                    int columns = Math.Min(tileWidth, width - tileX);
                    for (int y = 0; y < Math.Min(tileHeight, height - tileY); y++)
                    {
                        var row = tile.AsSpan(y * tileWidth * planePixelSize, columns * planePixelSize);
                        CopyPlane(row, pixels, (tileY + y) * width + tileX, plane, planePixelSize, pixelSize);
                    }
                }
            }
            else
            {
                var row = new byte[tiff.ScanlineSize()];
                for (short plane = 0; plane < planeCount; plane++)
                for (int y = 0; y < height; y++)
                {
                    if (!tiff.ReadScanline(row, y, plane))
                        throw new InvalidDataException($"The row {y} cannot be read.");

                    CopyPlane(row.AsSpan(0, width * planePixelSize), pixels, y * width, plane, planePixelSize, pixelSize);
                }
            }
        }

        // Copies a run of pixels of one plane to their place in the interleaved pixels.
        private static void CopyPlane(ReadOnlySpan<byte> source, Span<byte> pixels, int firstPixel, int plane, int planePixelSize, int pixelSize)
        {
            if (planePixelSize == pixelSize)
            {
                source.CopyTo(pixels.Slice(firstPixel * pixelSize));
                return;
            }

            int offset = firstPixel * pixelSize + plane * planePixelSize;
            for (int i = 0; i < source.Length; i += planePixelSize, offset += pixelSize)
                source.Slice(i, planePixelSize).CopyTo(pixels.Slice(offset, planePixelSize));
        }

        // Writes one channel, or RGBA with gray copied to red, green and blue and an opaque alpha when the image has none.
        private static void Expand<T>(ReadOnlySpan<byte> sourceBytes, Span<byte> targetBytes, int samplesPerPixel, int colorChannels, int targetChannels, bool invert, T one)
            where T : unmanaged, INumberBase<T>
        {
            var source = MemoryMarshal.Cast<byte, T>(sourceBytes);
            var target = MemoryMarshal.Cast<byte, T>(targetBytes);
            bool hasAlpha = samplesPerPixel > colorChannels;
            int colorTargets = Math.Min(targetChannels, 3);
            for (int s = 0, t = 0; t < target.Length; s += samplesPerPixel, t += targetChannels)
            {
                for (int c = 0; c < colorTargets; c++)
                {
                    var value = source[s + (colorChannels == 1 ? 0 : c)];
                    target[t + c] = invert ? one - value : value;
                }

                if (targetChannels == 4)
                    target[t + 3] = hasAlpha ? source[s + colorChannels] : one;
            }
        }

        private readonly record struct DecodedImage(int Width, int Height, PixelFormat Format, int AlphaDepth, byte[] Pixels);

        // LibTiff.Net reports to one handler for the whole process, which writes to the console by default.
        private sealed class ThrowingErrorHandler : TiffErrorHandler
        {
            public override void ErrorHandler(Tiff tif, string method, string format, params object[] args)
                => throw new InvalidDataException(string.Format(format, args));

            public override void WarningHandler(Tiff tif, string method, string format, params object[] args)
                => Log.Verbose($"{tif?.FileName()}: {string.Format(format, args)}");
        }
    }
}
