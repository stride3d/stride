// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11

using System;
using System.Collections.Generic;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

using Stride.Core;

namespace Stride.Graphics;

// Direct3D 11 can't copy between Textures and Buffers. A copy of a Texture into a Read Buffer goes into a native
// staging Texture the Buffer owns, and the Buffer's next CPU access or copy writes its rows into the Buffer, in order.
public unsafe partial class Buffer
{
    // A native staging Texture of one subresource: the resource, and what it holds
    private sealed class StagingTexture(ID3D11Resource* resource, PixelFormat format, int width, int height, int depth, TextureDimension dimension)
    {
        public ID3D11Resource* Resource = resource;
        public readonly PixelFormat Format = format;
        public readonly int Width = width, Height = height, Depth = depth;
        public readonly TextureDimension Dimension = dimension;
    }

    // The staging Textures of the copies not written into the Buffer yet, oldest first, with where they go
    private List<(StagingTexture Staging, TextureFootprint Footprint)> pendingTextureCopies;

    // The staging Textures the copies use, least recently used first, kept for the next copies of the same format and size
    private List<StagingTexture> textureCopyStagings;

    // The staging Textures no pending copy uses that the Buffer keeps; it releases the least recently used ones beyond
    private const int MaxFreeTextureCopyStagings = 4;

    /// <summary>
    ///   Gets the number of native staging Textures the Buffer holds for copies of Textures into it.
    /// </summary>
    internal int TextureCopyStagingCount => textureCopyStagings?.Count ?? 0;

    /// <summary>
    ///   Gets a staging Texture for a copy into this Buffer at <paramref name="footprint"/>: one of the Buffer's that no
    ///   pending copy uses, or that only a copy the new one overwrites uses, or a new one.
    /// </summary>
    internal ID3D11Resource* GetTextureCopyStaging(Texture source, TextureFootprint footprint)
    {
        // A block-compressed Texture is a whole number of blocks, even when its small mips are not
        var format = footprint.Format;
        var width = format.IsCompressed ? (footprint.Width + format.BlockWidth - 1) / format.BlockWidth * format.BlockWidth : footprint.Width;
        var height = format.IsCompressed ? (footprint.Height + format.BlockHeight - 1) / format.BlockHeight * format.BlockHeight : footprint.Height;

        var dimension = source.Dimension == TextureDimension.TextureCube ? TextureDimension.Texture2D : source.Dimension;

        textureCopyStagings ??= [];
        for (var i = 0; i < textureCopyStagings.Count; i++)
        {
            var staging = textureCopyStagings[i];
            if (staging.Format == format && staging.Width == width && staging.Height == height &&
                staging.Depth == footprint.Depth && staging.Dimension == dimension && IsFreeFor(staging))
            {
                // Most recently used last
                textureCopyStagings.RemoveAt(i);
                textureCopyStagings.Add(staging);
                return staging.Resource;
            }
        }

        var newStaging = new StagingTexture(CreateStagingTexture(GraphicsDevice, dimension, format, width, height, footprint.Depth), format, width, height, footprint.Depth, dimension);
        textureCopyStagings.Add(newStaging);
        return newStaging.Resource;

        // The device context runs the copies in order: a staging Texture whose pending copy the new one overwrites can take it
        bool IsFreeFor(StagingTexture staging)
        {
            foreach (var (pending, pendingFootprint) in pendingTextureCopies ?? [])
            {
                if (pending == staging && !Overwrites(footprint, pendingFootprint))
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    ///   Gets a value indicating whether a copy at <paramref name="footprint"/> writes every byte a copy at
    ///   <paramref name="earlier"/> writes.
    /// </summary>
    private static bool Overwrites(TextureFootprint footprint, TextureFootprint earlier)
        => footprint.Offset == earlier.Offset && footprint.RowPitch == earlier.RowPitch && footprint.SlicePitch == earlier.SlicePitch &&
           footprint.RowSize >= earlier.RowSize && footprint.RowCount >= earlier.RowCount && footprint.Depth >= earlier.Depth;

    /// <summary>
    ///   Releases the least recently used staging Textures no pending copy uses, beyond <see cref="MaxFreeTextureCopyStagings"/>.
    /// </summary>
    private void ReleaseFreeTextureCopyStagings()
    {
        if (textureCopyStagings is null)
            return;

        var freeCount = 0;
        for (var i = textureCopyStagings.Count - 1; i >= 0; i--)
        {
            var staging = textureCopyStagings[i];
            if (IsPending(staging) || ++freeCount <= MaxFreeTextureCopyStagings)
                continue;

            staging.Resource->Release();
            staging.Resource = null;
            textureCopyStagings.RemoveAt(i);
        }

        bool IsPending(StagingTexture staging)
        {
            foreach (var (pending, _) in pendingTextureCopies ?? [])
            {
                if (pending == staging)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    ///   Creates a native staging Texture of one subresource, which the CPU reads or writes.
    /// </summary>
    internal static ID3D11Resource* CreateStagingTexture(GraphicsDevice graphicsDevice, TextureDimension dimension, PixelFormat format, int width, int height, int depth,
                                                         CpuAccessFlag cpuAccess = CpuAccessFlag.Read)
    {
        var device = graphicsDevice.NativeDevice;
        HResult result;
        ID3D11Resource* resource;
        switch (dimension)
        {
            case TextureDimension.Texture1D:
            {
                var description = new Texture1DDesc
                {
                    Width = (uint) width, MipLevels = 1, ArraySize = 1, Format = (Format) format,
                    Usage = Silk.NET.Direct3D11.Usage.Staging, CPUAccessFlags = (uint) cpuAccess
                };
                ComPtr<ID3D11Texture1D> texture = default;
                result = device.CreateTexture1D(in description, pInitialData: null, ref texture);
                resource = (ID3D11Resource*) texture.Handle;
                break;
            }
            case TextureDimension.Texture3D:
            {
                var description = new Texture3DDesc
                {
                    Width = (uint) width, Height = (uint) height, Depth = (uint) depth, MipLevels = 1, Format = (Format) format,
                    Usage = Silk.NET.Direct3D11.Usage.Staging, CPUAccessFlags = (uint) cpuAccess
                };
                ComPtr<ID3D11Texture3D> texture = default;
                result = device.CreateTexture3D(in description, pInitialData: null, ref texture);
                resource = (ID3D11Resource*) texture.Handle;
                break;
            }
            default:
            {
                var description = new Texture2DDesc
                {
                    Width = (uint) width, Height = (uint) height, MipLevels = 1, ArraySize = 1, Format = (Format) format,
                    SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
                    Usage = Silk.NET.Direct3D11.Usage.Staging, CPUAccessFlags = (uint) cpuAccess
                };
                ComPtr<ID3D11Texture2D> texture = default;
                result = device.CreateTexture2D(in description, pInitialData: null, ref texture);
                resource = (ID3D11Resource*) texture.Handle;
                break;
            }
        }
        if (result.IsFailure)
            result.Throw();
        return resource;
    }

    /// <summary>
    ///   Records that a staging Texture of the Buffer holds a copy that goes into the Buffer at <paramref name="footprint"/>,
    ///   and forgets the pending copies it overwrites.
    /// </summary>
    internal void AddPendingTextureCopy(ID3D11Resource* staging, TextureFootprint footprint)
    {
        foreach (var candidate in textureCopyStagings)
        {
            if (candidate.Resource == staging)
            {
                pendingTextureCopies ??= [];
                pendingTextureCopies.RemoveAll(pending => Overwrites(footprint, pending.Footprint));
                pendingTextureCopies.Add((candidate, footprint));
                ReleaseFreeTextureCopyStagings();
                return;
            }
        }
        throw new ArgumentException("Not a staging Texture of this Buffer.", nameof(staging));
    }

    /// <summary>
    ///   Writes the pending copies of Textures into the Buffer, oldest first.
    /// </summary>
    /// <param name="doNotWait">
    ///   <see langword="true"/> to stop at the first copy the GPU has not finished; the copies written so far stay written.
    /// </param>
    /// <returns><see langword="true"/> if no copy is pending any more.</returns>
    internal bool ResolvePendingTextureCopies(bool doNotWait)
    {
        if (pendingTextureCopies is not { Count: > 0 })
            return true;

        var context = GraphicsDevice.NativeDeviceContext.Handle;
        var mapFlags = (uint) (doNotWait ? MapFlag.DONotWait : 0);

        MappedSubresource bufferMemory = default;
        HResult result = context->Map((ID3D11Resource*) nativeBuffer, Subresource: 0, Silk.NET.Direct3D11.Map.ReadWrite, mapFlags, ref bufferMemory);
        if (doNotWait && result == DxgiConstants.ErrorWasStillDrawing)
            return false;
        if (result.IsFailure)
            result.Throw();

        var resolved = 0;
        try
        {
            foreach (var (staging, footprint) in pendingTextureCopies)
            {
                MappedSubresource texels = default;
                result = context->Map(staging.Resource, Subresource: 0, Silk.NET.Direct3D11.Map.Read, mapFlags, ref texels);
                if (doNotWait && result == DxgiConstants.ErrorWasStillDrawing)
                    break;
                if (result.IsFailure)
                    result.Throw();

                for (int slice = 0; slice < footprint.Depth; slice++)
                {
                    var sourceSlice = (byte*) texels.PData + (long) slice * texels.DepthPitch;
                    var destinationSlice = (byte*) bufferMemory.PData + footprint.Offset + slice * footprint.SlicePitch;
                    for (int row = 0; row < footprint.RowCount; row++)
                    {
                        var destinationRow = destinationSlice + (long) row * footprint.RowPitch;
                        var sourceRow = sourceSlice + (long) row * texels.RowPitch;
                        if (Texture.HasStencilPlane(staging.Format))
                            ReadPlaneRow(sourceRow, destinationRow, footprint.Width, staging.Format, stencil: footprint.Format == PixelFormat.R8_UInt);
                        else
                            MemoryUtilities.CopyWithAlignmentFallback(destinationRow, sourceRow, (uint) footprint.RowSize);
                    }
                }

                context->Unmap(staging.Resource, Subresource: 0);
                resolved++;
            }
        }
        finally
        {
            context->Unmap((ID3D11Resource*) nativeBuffer, Subresource: 0);
            pendingTextureCopies.RemoveRange(0, resolved);
            ReleaseFreeTextureCopyStagings();
        }

        return pendingTextureCopies.Count == 0;
    }

    /// <summary>
    ///   Waits until the CPU can read the Read Buffer: the GPU has run the copies into it, the pending copies of
    ///   Textures included.
    /// </summary>
    /// <param name="doNotWait"><see langword="true"/> to only ask, with <c>D3D11_MAP_FLAG_DO_NOT_WAIT</c>.</param>
    /// <returns><see langword="true"/> if the CPU can read the Buffer.</returns>
    internal bool WaitUntilReadable(bool doNotWait)
    {
        if (!ResolvePendingTextureCopies(doNotWait))
            return false;

        var context = GraphicsDevice.NativeDeviceContext.Handle;
        MappedSubresource memory = default;
        HResult result = context->Map((ID3D11Resource*) nativeBuffer, Subresource: 0, Silk.NET.Direct3D11.Map.Read, (uint) (doNotWait ? MapFlag.DONotWait : 0), ref memory);
        if (doNotWait && result == DxgiConstants.ErrorWasStillDrawing)
            return false;
        if (result.IsFailure)
            result.Throw();

        context->Unmap((ID3D11Resource*) nativeBuffer, Subresource: 0);
        return true;
    }

    /// <summary>
    ///   Copies one plane of a row of interleaved depth-stencil texels: the depth (the low 24 bits of a D24S8 texel, with the
    ///   high 8 bits cleared, or the float of a D32S8 one) or the stencil byte, as Direct3D 12 and Vulkan place them.
    /// </summary>
    internal static void ReadPlaneRow(byte* texels, byte* plane, int width, PixelFormat format, bool stencil)
    {
        var texelSize = format is PixelFormat.D24_UNorm_S8_UInt or PixelFormat.R24G8_Typeless ? 4 : 8;
        for (int x = 0; x < width; x++, texels += texelSize)
        {
            if (stencil)
                plane[x] = texelSize == 4 ? (byte) (*(uint*) texels >> 24) : texels[4];
            else
                ((uint*) plane)[x] = texelSize == 4 ? *(uint*) texels & 0x00FFFFFF : *(uint*) texels;
        }
    }

    /// <summary>
    ///   Writes one plane of a row of interleaved depth-stencil texels, keeping the other plane.
    /// </summary>
    internal static void WritePlaneRow(byte* plane, byte* texels, int width, PixelFormat format, bool stencil)
    {
        var texelSize = format is PixelFormat.D24_UNorm_S8_UInt or PixelFormat.R24G8_Typeless ? 4 : 8;
        for (int x = 0; x < width; x++, texels += texelSize)
        {
            if (texelSize == 4)
            {
                var word = *(uint*) texels;
                *(uint*) texels = stencil ? (word & 0x00FFFFFF) | ((uint) plane[x] << 24) : (word & 0xFF000000) | (((uint*) plane)[x] & 0x00FFFFFF);
            }
            else if (stencil)
                texels[4] = plane[x];
            else
                *(uint*) texels = ((uint*) plane)[x];
        }
    }

    /// <summary>
    ///   Releases the staging resources of the copies between Textures and the Buffer, and forgets the pending copies.
    /// </summary>
    private void DisposeTextureCopies()
    {
        pendingTextureCopies?.Clear();
        foreach (var staging in textureCopyStagings ?? [])
        {
            staging.Resource->Release();
            staging.Resource = null;
        }
        textureCopyStagings?.Clear();

    }
}

#endif
