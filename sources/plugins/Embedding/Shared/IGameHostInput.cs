// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using Stride.Input;

namespace Stride.Embedding;

/// <summary>
/// Gives the input events that a view receives on its UI thread to the game of a <see cref="GameHost"/>.
/// </summary>
internal interface IGameHostInput : IDisposable
{
    /// <summary>
    /// Adds the input source of the view to the game the first time, then applies the events queued since the last update.
    /// Called on the game thread before each update of the input system.
    /// </summary>
    void Update(InputManager input);

    /// <summary>
    /// Forgets the input source and the queued events after the game ended. Called on the UI thread.
    /// </summary>
    void Detach();
}
