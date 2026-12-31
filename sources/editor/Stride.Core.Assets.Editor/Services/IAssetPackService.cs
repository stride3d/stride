// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels;

namespace Stride.Core.Assets.Editor.Services;

/// <summary>
/// Shows the <em>Add asset pack</em> window, where the user adds asset packs to a package of the open session. Registered by
/// the editors that have the window (the cross-platform Game Studio); the command is enabled only when it is.
/// </summary>
public interface IAssetPackService
{
    /// <summary>
    /// Shows the window over the editor and returns once it is closed.
    /// </summary>
    /// <param name="session">The open session.</param>
    /// <param name="target">The package that the window proposes, null to let it choose.</param>
    Task ShowAddAssetPackAsync(SessionViewModel session, PackageViewModel? target);
}
