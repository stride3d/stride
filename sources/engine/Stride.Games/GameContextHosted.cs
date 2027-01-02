// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Graphics;

namespace Stride.Games;

/// <summary>
/// A <see cref="GameContext"/> for a game hosted in a view of a UI framework.
/// </summary>
public class GameContextHosted : GameContext<IHostSurface>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GameContextHosted"/> class.
    /// </summary>
    /// <param name="surface">
    /// The surface the game renders into: an <see cref="ISwapChainPanelProvider"/> for Direct3D, or an
    /// <see cref="INativeSurfaceProvider"/> for Vulkan on Android and iOS.
    /// </param>
    public GameContextHosted(IHostSurface surface)
        : base(surface ?? throw new ArgumentNullException(nameof(surface)))
    {
        ContextType = AppContextType.Hosted;
    }
}
