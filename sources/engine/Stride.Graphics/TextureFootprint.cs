// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   Where the texels of one subresource of a <see cref="Texture"/>, or of a box of texels of one, lie in a <see cref="Buffer"/>, for
///   <see cref="CommandList.CopyTextureToBuffer"/> and <see cref="CommandList.CopyBufferToTexture"/>.
/// </summary>
/// <remarks>
///   Get it from <see cref="Texture.GetCopyableFootprints"/>: the row pitch and the offset follow the alignment rules of
///   the graphics API. A row is a row of texels, or of blocks for a block-compressed format.
/// </remarks>
/// <param name="Offset">The offset of the first row in the Buffer, in bytes.</param>
/// <param name="RowPitch">The bytes from the start of a row to the start of the next one.</param>
/// <param name="RowCount">The number of rows of one depth slice.</param>
/// <param name="RowSize">The bytes of texel data in a row, without the padding up to <paramref name="RowPitch"/>.</param>
/// <param name="Width">The width of the subresource or the box, in texels.</param>
/// <param name="Height">The height of the subresource or the box, in texels.</param>
/// <param name="Depth">The number of depth slices.</param>
/// <param name="Format">The format of the texels.</param>
public readonly record struct TextureFootprint(long Offset, int RowPitch, int RowCount, int RowSize,
                                               int Width, int Height, int Depth, PixelFormat Format)
{
    /// <summary>
    ///   Gets the bytes from the start of a depth slice to the start of the next one.
    /// </summary>
    public long SlicePitch => (long) RowPitch * RowCount;

    /// <summary>
    ///   Gets the bytes the subresource takes from <see cref="Offset"/>: the last row has no padding.
    /// </summary>
    public long Size => SlicePitch * (Depth - 1) + (long) RowPitch * (RowCount - 1) + RowSize;

    /// <summary>
    ///   Gets the bytes of the texel data without any padding, as <see cref="Texture.GetData{TData}(CommandList, int, int)"/> returns it.
    /// </summary>
    public long TightSize => (long) RowSize * RowCount * Depth;
}
