// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D

using System;

using Silk.NET.Core.Native;

namespace Stride.Graphics;

/// <summary>
///   Provides utility methods for converting between <see cref="GraphicsProfile"/> and <see cref="D3DFeatureLevel"/>.
/// </summary>
internal static class GraphicsProfileHelper
{
    /// <summary>
    ///   Converts <see cref="GraphicsProfile"/>s to the corresponding <see cref="D3DFeatureLevel"/>s, in the same order.
    /// </summary>
    /// <param name="profiles">The <see cref="GraphicsProfile"/>s to convert.</param>
    /// <returns>An array of Direct3D <see cref="D3DFeatureLevel"/>s.</returns>
    public static D3DFeatureLevel[] ToFeatureLevel(this ReadOnlySpan<GraphicsProfile> profiles)
    {
        var featureLevels = new D3DFeatureLevel[profiles.Length];
        for (int i = 0; i < profiles.Length; i++)
            featureLevels[i] = profiles[i].ToFeatureLevel();

        return featureLevels;
    }

    /// <summary>
    ///   Converts a <see cref="GraphicsProfile"/> to its corresponding <see cref="D3DFeatureLevel"/>.
    /// </summary>
    /// <param name="profile">A <see cref="GraphicsProfile"/> to convert.</param>
    /// <returns>A Direct3D <see cref="D3DFeatureLevel"/>.</returns>
    /// <remarks>
    ///   <see cref="GraphicsProfile.Level_11_2"/> gives <see cref="D3DFeatureLevel.Level111"/>: Direct3D has no feature level 11.2.
    /// </remarks>
    public static D3DFeatureLevel ToFeatureLevel(this GraphicsProfile profile)
        => profile == GraphicsProfile.Level_11_2 ? D3DFeatureLevel.Level111 : (D3DFeatureLevel)profile;

    /// <summary>
    ///   Converts a <see cref="D3DFeatureLevel"/> to its corresponding <see cref="GraphicsProfile"/>.
    /// </summary>
    /// <param name="level">A <see cref="D3DFeatureLevel"/> to convert.</param>
    /// <returns>A Stride <see cref="GraphicsProfile"/>.</returns>
    public static GraphicsProfile FromFeatureLevel(D3DFeatureLevel level) => (GraphicsProfile) level;
}

#endif
