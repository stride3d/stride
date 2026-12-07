// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

public partial struct TextureDescription
{
    /// <summary>
    ///   Creates a new <see cref="TextureDescription"/> for a cube-map composed of six two-dimensional (2D) <see cref="Texture"/>s
    ///   with a single mipmap.
    /// </summary>
    /// <param name="size">
    ///   The size in texels of the faces of the cube Texture.
    ///   As the Texture is a cube, this single value specifies both the width and the height.
    /// </param>
    /// <param name="format">The format to use.</param>
    /// <param name="textureFlags">
    ///   A combination of flags determining what kind of Texture and how the is should behave
    ///   (i.e. how it is bound, how can it be read / written, etc.).
    ///   By default, it is <see cref="TextureFlags.ShaderResource"/>.
    /// </param>
    /// <param name="cpuAccess">How the CPU reaches the memory of the Texture. By default, <see cref="CpuAccess.None"/>.</param>
    /// <returns>A new description for a cube-map Texture.</returns>
    public static TextureDescription NewCube(int size, PixelFormat format, TextureFlags textureFlags = TextureFlags.ShaderResource, CpuAccess cpuAccess = CpuAccess.None)
    {
        return NewCube(size, MipMapCount.One, format, textureFlags, cpuAccess);
    }

    /// <summary>
    ///   Creates a new <see cref="TextureDescription"/> for a cube-map composed of six two-dimensional (2D) <see cref="Texture"/>s.
    /// </summary>
    /// <param name="size">
    ///   The size in texels of the faces of the cube Texture.
    ///   As the Texture is a cube, this single value specifies both the width and the height.
    /// </param>
    /// <param name="mipCount">
    ///   <para>
    ///     A <see cref="MipMapCount"/> structure describing the number of mipmaps for the Texture.
    ///     Specify <see cref="MipMapCount.Auto"/> to have <strong>all mipmaps</strong>, or
    ///     <see cref="MipMapCount.One"/> to indicate a <strong>single mipmap</strong>, or
    ///     any number greater than 1 for a particular mipmap count.
    ///   </para>
    ///   <para>
    ///     You can also specify a number (which will be converted implicitly) or a <see cref="bool"/>.
    ///     See <see cref="MipMapCount"/> for more information about accepted values.
    ///   </para>
    /// </param>
    /// <param name="format">The format to use.</param>
    /// <param name="textureFlags">
    ///   A combination of flags determining what kind of Texture and how the is should behave
    ///   (i.e. how it is bound, how can it be read / written, etc.).
    ///   By default, it is <see cref="TextureFlags.ShaderResource"/>.
    /// </param>
    /// <param name="cpuAccess">How the CPU reaches the memory of the Texture. By default, <see cref="CpuAccess.None"/>.</param>
    /// <returns>A new description for a cube-map Texture.</returns>
    public static TextureDescription NewCube(int size, MipMapCount mipCount, PixelFormat format, TextureFlags textureFlags = TextureFlags.ShaderResource, CpuAccess cpuAccess = CpuAccess.None)
    {
        return NewCube(size, format, textureFlags, mipCount, cpuAccess);
    }

    private static TextureDescription NewCube(int size, PixelFormat format, TextureFlags textureFlags, int mipCount, CpuAccess cpuAccess)
    {
        var desc = New2D(size, size, format, textureFlags, mipCount, arraySize: 6, cpuAccess, MultisampleCount.None);
        desc.Dimension = TextureDimension.TextureCube;
        return desc;
    }
}
