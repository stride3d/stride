// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.Versioning;

namespace Stride.VisualStudio.Commands;

/// <summary>The kinds of Stride versions, which the Update Stride dialog shows on request.</summary>
internal enum VersionKind
{
    Release,
    Prerelease,
    Nightly,
    LocalBuild,
}

/// <summary>
/// The versions the Update Stride dialog offers to upgrade a solution to.
/// </summary>
internal static class UpgradeTargets
{
    /// <summary>
    /// The kind of <paramref name="version"/>, as <c>PackageVersion</c> of Stride.Core.Design tells them apart. Custom builds,
    /// which the CLI lists only with their tag, count as pre-releases.
    /// </summary>
    public static VersionKind KindOf(NuGetVersion version)
    {
        var label = version.Release;
        if (label.Length == 0)
            return VersionKind.Release;
        if (label.StartsWith("nightly.", StringComparison.OrdinalIgnoreCase) || label.Contains(".nightly.", StringComparison.OrdinalIgnoreCase))
            return VersionKind.Nightly;
        if (label.StartsWith("dev", StringComparison.OrdinalIgnoreCase) || label.Contains("-dev", StringComparison.OrdinalIgnoreCase))
            return VersionKind.LocalBuild;
        return VersionKind.Prerelease;
    }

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
