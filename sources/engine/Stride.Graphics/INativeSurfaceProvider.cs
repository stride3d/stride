// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Graphics;

/// <summary>
/// Provides the native surface a game renders into with Vulkan when it is hosted in a platform view.
/// </summary>
public interface INativeSurfaceProvider : IHostSurface
{
    /// <summary>
    /// Gets the native surface handle: an <c>ANativeWindow</c> on Android or a <c>CAMetalLayer</c> on iOS.
    /// </summary>
    /// <remarks>
    /// The handle can change while the game runs. It is zero while the view has no surface, and the game doesn't draw then.
    /// </remarks>
    IntPtr NativeSurface { get; }
}
