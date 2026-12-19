// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using Stride.Games;

namespace Stride.Embedding;

/// <summary>
/// The platform part of a view whose game runs in a <see cref="GameHost"/>.
/// </summary>
internal interface IGameHostView
{
    /// <summary>
    /// Gets a value indicating whether the view can show a game now: it is in a window, has a size and has a surface.
    /// </summary>
    bool CanStartGame { get; }

    /// <summary>
    /// Gets the width of the view, in pixels.
    /// </summary>
    int PixelWidth { get; }

    /// <summary>
    /// Gets the height of the view, in pixels.
    /// </summary>
    int PixelHeight { get; }

    /// <summary>
    /// Gets the name of the game thread, as debuggers show it.
    /// </summary>
    string GameThreadName { get; }

    /// <summary>
    /// Creates the context of a game that renders into the view.
    /// </summary>
    GameContext CreateGameContext(int width, int height);

    /// <summary>
    /// Runs an action later on the UI thread of the view. Called from the game thread.
    /// </summary>
    void PostToUIThread(Action action);
}
