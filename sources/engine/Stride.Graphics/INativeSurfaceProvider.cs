// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
/// Provides the native surface a game renders into when it is hosted in a platform view.
/// </summary>
/// <remarks>
/// The game thread reads the properties, while size and focus changes raise the events on the UI thread.
/// </remarks>
public interface INativeSurfaceProvider
{
    /// <summary>
    /// Gets the width of the surface, in pixels.
    /// </summary>
    int Width { get; }

    /// <summary>
    /// Gets the height of the surface, in pixels.
    /// </summary>
    int Height { get; }

    /// <summary>
    /// Gets the native surface handle: an <c>ANativeWindow</c> on Android or a <c>CAMetalLayer</c> on iOS.
    /// </summary>
    IntPtr NativeSurface { get; }

    /// <summary>
    /// Gets a value indicating whether the surface is visible.
    /// </summary>
    bool IsVisible { get; }

    /// <summary>
    /// Gets a value indicating whether the surface has focus.
    /// </summary>
    bool IsFocused { get; }

    /// <summary>
    /// Occurs when the surface size changes.
    /// </summary>
    event EventHandler SizeChanged;

    /// <summary>
    /// Occurs when the surface focus changes.
    /// </summary>
    event EventHandler FocusChanged;
}
