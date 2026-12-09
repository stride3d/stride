// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Assets;

/// <summary>
/// What a build of a game is doing, for a host that shows its progress (<see cref="VSProjectHelper.CompileProjectAssemblyAsync"/>).
/// </summary>
/// <param name="Project">The name of the project the progress is about.</param>
/// <param name="Phase">What the build of the project does.</param>
/// <param name="Done">In <see cref="GameBuildPhase.Assets"/>, the assets compiled or found up to date so far.</param>
/// <param name="Total">In <see cref="GameBuildPhase.Assets"/>, the assets of the build.</param>
/// <param name="Running">In <see cref="GameBuildPhase.Assets"/>, the asset that has been compiling the longest, if any.</param>
public readonly record struct GameBuildProgress(string Project, GameBuildPhase Phase, int Done = 0, int Total = 0, string? Running = null);

/// <summary>
/// The phases of the build of a project of a game.
/// </summary>
public enum GameBuildPhase
{
    /// <summary>
    /// MSBuild builds the project: its code.
    /// </summary>
    Project,

    /// <summary>
    /// The asset compiler loads the project and prepares its assets.
    /// </summary>
    LoadingAssets,

    /// <summary>
    /// The asset compiler compiles the assets.
    /// </summary>
    Assets,

    /// <summary>
    /// The asset compiler writes the bundles.
    /// </summary>
    Bundles,

    /// <summary>
    /// The asset compiler ended.
    /// </summary>
    AssetsDone,
}
