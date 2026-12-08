// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.Versioning;

namespace Stride.VisualStudio.Commands;

/// <summary>
/// The versions the Update Stride dialog offers to upgrade a solution to.
/// </summary>
internal static class UpgradeTargets
{
    // In-place upgrade is only supported from Stride 4.4.0 onwards (older asset compilers lack the verb).
    private static readonly Version Floor = new(4, 4);

    /// <summary>
    /// The versions of <paramref name="available"/> newer than <paramref name="references"/>, from 4.4 on, newest first, and
    /// <paramref name="references"/> itself when they were raised by hand: upgrading to it runs the steps skipped since the
    /// upgrade record. Never a version below the references: the upgrade doesn't take the packages back.
    /// </summary>
    public static IReadOnlyList<NuGetVersion> Offered(IEnumerable<NuGetVersion> available, NuGetVersion references, bool raisedByHand)
    {
        var offered = available.Where(version => version > references && new Version(version.Major, version.Minor) >= Floor);
        if (raisedByHand)
            offered = offered.Append(references);
        return offered.Distinct().OrderByDescending(version => version).ToList();
    }
}
