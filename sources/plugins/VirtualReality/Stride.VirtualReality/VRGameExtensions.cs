// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Games;

namespace Stride.VirtualReality;

/// <summary>
/// The VR shortcut of a game, <c>Game.VRDeviceSystem</c>; a script reaches it through its <c>Game</c> property.
/// </summary>
public static class VRGameExtensions
{
    extension(IGame game)
    {
        /// <summary>
        /// Gets the VR device system, or <see langword="null"/> when the game has none (such as the editor's games).
        /// </summary>
        public VRDeviceSystem VRDeviceSystem => game.Services.GetService<VRDeviceSystem>();
    }
}
