// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Graphics;

namespace Stride.Games;

/// <summary>
/// A <see cref="GameContext"/> for rendering into a WinUI 3 <c>SwapChainPanel</c>.
/// </summary>
public class GameContextWinUI3 : GameContext<ISwapChainPanelProvider>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GameContextWinUI3"/> class.
    /// </summary>
    /// <param name="panel">The panel provider the game renders into.</param>
    /// <param name="requestedWidth">The requested back-buffer width, in pixels.</param>
    /// <param name="requestedHeight">The requested back-buffer height, in pixels.</param>
    /// <param name="isUserManagingRun">Whether the caller manages the game loop.</param>
    public GameContextWinUI3(ISwapChainPanelProvider panel, int requestedWidth = 0, int requestedHeight = 0, bool isUserManagingRun = false)
        : base(panel ?? throw new ArgumentNullException(nameof(panel)), requestedWidth, requestedHeight, isUserManagingRun)
    {
        ContextType = AppContextType.WinUI3;
    }
}
