// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   Exposes a XAML swap-chain panel, such as a WinUI 3 <c>SwapChainPanel</c>, to a Direct3D <see cref="GraphicsDevice"/>.
/// </summary>
/// <remarks>
///   The game thread calls <see cref="SetSwapChain"/>; the implementation marshals calls on UI objects to its UI thread.
/// </remarks>
public interface ISwapChainPanelProvider : IHostSurface
{
    /// <summary>Gets the horizontal scale from layout units to pixels.</summary>
    float CompositionScaleX { get; }

    /// <summary>Gets the vertical scale from layout units to pixels.</summary>
    float CompositionScaleY { get; }

    /// <summary>Associates a native swap chain with the panel, or detaches it when <paramref name="swapChain"/> is zero.</summary>
    void SetSwapChain(IntPtr swapChain);
}
