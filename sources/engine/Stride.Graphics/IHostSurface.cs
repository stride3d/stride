// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
///   Provides the size, visibility and focus of the surface a game renders into when a UI framework hosts it.
/// </summary>
/// <remarks>
///   <para>
///     The surface also implements the interface of what it gives to the graphics API: <see cref="ISwapChainPanelProvider"/>
///     for Direct3D, or <see cref="INativeSurfaceProvider"/> for Vulkan.
///   </para>
///   <para>
///     The game thread reads the properties, so they return thread-safe snapshots. The events are raised on the UI thread.
///   </para>
/// </remarks>
public interface IHostSurface
{
    /// <summary>
    ///   Gets the width of the surface, in pixels.
    /// </summary>
    int Width { get; }

    /// <summary>
    ///   Gets the height of the surface, in pixels.
    /// </summary>
    int Height { get; }

    /// <summary>
    ///   Gets a value indicating whether the surface is visible.
    /// </summary>
    bool IsVisible { get; }

    /// <summary>
    ///   Gets a value indicating whether the surface has focus.
    /// </summary>
    bool IsFocused { get; }

    /// <summary>
    ///   Occurs when the size of the surface, or its scale, changes.
    /// </summary>
    event EventHandler SizeChanged;

    /// <summary>
    ///   Occurs when the surface gains or loses focus.
    /// </summary>
    event EventHandler FocusChanged;
}
