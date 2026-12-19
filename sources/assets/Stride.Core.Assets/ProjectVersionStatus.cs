// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Assets;

/// <summary>
/// What opening a project does with the editor, from the version of a package the project references (see <see cref="PackageUpgrader.CheckVersion"/>).
/// </summary>
public enum ProjectVersionStatus
{
    /// <summary>The project is on the editor's version: it opens as it is.</summary>
    Current,

    /// <summary>The project is on an older version: opening it upgrades it to the editor's version.</summary>
    Upgrade,

    /// <summary>The project is on another build of the editor's version number, one of them a local build, which has no order: it moves to the editor's build.</summary>
    Switch,

    /// <summary>The project is on a newer version that the editor still opens: it moves back to the editor's version.</summary>
    Downgrade,

    /// <summary>The project is on a newer version: the editor doesn't open it.</summary>
    TooNew,

    /// <summary>The project is on a version older than the upgrader supports: the editor doesn't open it.</summary>
    TooOld,
}
