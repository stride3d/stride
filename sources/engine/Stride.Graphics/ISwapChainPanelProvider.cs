// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   Exposes a XAML swap-chain panel, such as a WinUI 3 <c>SwapChainPanel</c>, to a <see cref="GraphicsDevice"/>.
/// </summary>
/// <remarks>
///   The game thread reads the members and calls <see cref="SetSwapChain"/>; the implementation returns thread-safe
///   snapshots and marshals calls on UI objects to its UI thread.
/// </remarks>
public interface ISwapChainPanelProvider
{
    /// <summary>Gets the drawable width of the panel in pixels.</summary>
    int Width { get; }

    /// <summary>Gets the drawable height of the panel in pixels.</summary>
    int Height { get; }

    /// <summary>Gets the horizontal scale from layout units to pixels.</summary>
    float CompositionScaleX { get; }

    /// <summary>Gets the vertical scale from layout units to pixels.</summary>
    float CompositionScaleY { get; }

    /// <summary>Gets a value indicating whether the panel is focused.</summary>
    bool IsFocused { get; }

    /// <summary>Gets a value indicating whether the panel is visible.</summary>
    bool IsVisible { get; }

    /// <summary>Associates a native swap chain with the panel, or detaches it when <paramref name="swapChain"/> is zero.</summary>
    void SetSwapChain(IntPtr swapChain);

    /// <summary>Occurs when the drawable size or composition scale of the panel changes.</summary>
    event EventHandler SizeChanged;

    /// <summary>Occurs when the panel gains or loses focus.</summary>
    event EventHandler FocusChanged;
}
