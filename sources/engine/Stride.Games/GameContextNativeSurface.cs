// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Graphics;

namespace Stride.Games;

/// <summary>
/// A <see cref="GameContext"/> for rendering into a native platform view.
/// </summary>
public class GameContextNativeSurface : GameContext<INativeSurfaceProvider>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GameContextNativeSurface"/> class.
    /// </summary>
    /// <param name="surface">The native surface provider the game renders into.</param>
    /// <param name="requestedWidth">The requested back-buffer width, in pixels.</param>
    /// <param name="requestedHeight">The requested back-buffer height, in pixels.</param>
    /// <param name="isUserManagingRun">Whether the caller manages the game loop.</param>
    public GameContextNativeSurface(INativeSurfaceProvider surface, int requestedWidth = 0, int requestedHeight = 0, bool isUserManagingRun = false)
        : base(surface ?? throw new ArgumentNullException(nameof(surface)), requestedWidth, requestedHeight, isUserManagingRun)
    {
        ContextType = AppContextType.NativeSurface;
    }
}
