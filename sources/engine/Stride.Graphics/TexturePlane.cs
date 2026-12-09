// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   Identifies a plane of a <see cref="Texture"/> whose format has several: the depth or the stencil of a depth-stencil
///   format with a stencil (<see cref="PixelFormat.D24_UNorm_S8_UInt"/>, <see cref="PixelFormat.D32_Float_S8X24_UInt"/>),
///   which copies to and from a Buffer take one at a time.
/// </summary>
/// <remarks>
///   In a Buffer, the depth plane of <see cref="PixelFormat.D24_UNorm_S8_UInt"/> has 32 bits per texel, the depth in the low
///   24 bits and the high 8 bits undefined (<see cref="PixelFormat.R24_UNorm_X8_Typeless"/>); the depth plane of
///   <see cref="PixelFormat.D32_Float_S8X24_UInt"/> is <see cref="PixelFormat.R32_Float"/>; a stencil plane is
///   <see cref="PixelFormat.R8_UInt"/>. A depth-only format has one plane, which needs no <see cref="TexturePlane"/>.
/// </remarks>
public enum TexturePlane
{
    /// <summary>
    ///   The depth plane.
    /// </summary>
    Depth = 0,

    /// <summary>
    ///   The stencil plane.
    /// </summary>
    Stencil = 1,
}
