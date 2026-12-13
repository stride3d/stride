// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.Configuration;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Packages;

namespace Stride.Core.Assets;

/// <summary>
/// The published builds that the code steps of an upgrade can run against when no feed has the version a project names.
/// </summary>
internal static class PublishedBuilds
{
    /// <summary>
    /// The builds of <paramref name="available"/> to try in place of <paramref name="fromVersion"/>, best first: those of the
    /// same number, newest first, then those above it and below <paramref name="below"/>, lowest first.
    /// </summary>
    /// <remarks>
    /// Every build of a number has the API that the gates of that number expect, and a build at or above the first gate of
    /// the code steps no longer has what they look for. A local build (<c>-devN</c>) is never taken: it is of one checkout, and
    /// changes. A fork's build takes the builds of its tag, and Stride's own only when the tag has none: the fork's number
    /// is the one of the Stride branch it merged, so Stride's build of that number has what the fork's code steps look for.
    /// </remarks>
    public static List<PackageVersion> Order(IEnumerable<PackageVersion> available, PackageVersion fromVersion, PackageVersion below)
    {
        var published = available.Where(x => !x.IsLocalBuild).Distinct().ToList();
        var tag = TagOf(fromVersion);
        var builds = published.Where(x => TagOf(x) == tag).ToList();
        if (tag is not null && builds.Count == 0)
            builds = [.. published.Where(x => TagOf(x) is null)];
        return [
            .. builds.Where(x => x.Version == fromVersion.Version).OrderDescending(),
            .. builds.Where(x => x.Version > fromVersion.Version && x.Version < below.Version).Order(),
        ];
    }

    /// <summary>
    /// The tag of a custom build (see <see cref="PackageVersion.CustomTag"/>), also of a fork's local build
    /// (<c>mystudio</c> for <c>4.5.10-mystudio-dev3</c>); <c>null</c> for a build of Stride.
    /// </summary>
    public static string? TagOf(PackageVersion version)
    {
        if (!version.IsLocalBuild)
            return version.CustomTag;
        var dev = version.SpecialVersion.IndexOf("-dev", StringComparison.OrdinalIgnoreCase);
        return dev > 0 ? new PackageVersion(version.Version, version.SpecialVersion[..dev]).CustomTag : null;
    }
}

partial class PackageSession
{
    // Each build tried is a restore: after these, the project is left as it was
    private const int MaxBuildsTried = 3;

    // A project's references that the load moved before the code pass, with the version the upgrade starts from and the
    // project file as it was: put back to the version of its record (see PutBackReferencesRaisedByHand), or pinned to a
    // published build of the version its code was written for (see BindPublishedBuild)
    private sealed record MovedReferences(PackageUpgrader Upgrader, PackageVersion From, string ProjectText)
    {
        // The published build the references name in place of From, or null when they name From
        public PackageVersion? Build { get; init; }
    }

    // A restore on a newer version of a package of an upgrader than the project names, as no feed has that version (NU1603),
    // with the sources the project restores from
    private sealed record SubstitutedRestore(string Package, NuGetVersion? Named, NuGetVersion? Resolved, IReadOnlyList<PackageSource> Sources)
    {
        // Why the code steps can't run, after published builds below a version were looked for when it is given
        public UpgradeStop ToStop(PackageVersion? searchedBelow)
        {
            var searched = Named is null || searchedBelow is null ? "" : $", nor a published build {FormatWindow(Named.Version, searchedBelow.Version)}";
            return new UpgradeStop($"no feed has {Package} {Named}, the version its code was written for{searched} (NuGet restored {Resolved} instead)",
                $"Set its {Package} references to a version that a feed has{(Named is null ? "" : $", such as a release or a nightly build of {Number(Named.Version)}")}, then upgrade again.");
        }

        // The numbers from one up to the patch before another: "of 4.5.4", "from 4.5.4 to 4.5.9", or "from 1.0.0 to below 2.0.0"
        private static string FormatWindow(Version from, Version below)
        {
            if (below.Build <= 0)
                return $"from {Number(from)} to below {Number(below)}";
            var last = new Version(below.Major, below.Minor, below.Build - 1);
            return last <= new Version(from.Major, from.Minor, Math.Max(from.Build, 0)) ? $"of {Number(from)}" : $"from {Number(from)} to {Number(last)}";
        }

        private static string Number(Version version) => $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }

    // The first gate of the code steps that run for a pending upgrade: the builds tried in place of its version are below it.
    // Without one, the upgrader's target.
    private static PackageVersion FirstGateOf(PendingCodeUpgrade pending)
        => CodeUpgradeRunner.Instance?.FindFirstGate(pending) ?? pending.Upgrader.Attribute.UpdatedVersionRange!.MinVersion!;

    // A reference to a package of an upgrader as the upgrade reads it: at the version the code was written for, when the load
    // pinned the reference to a published build of it
    private PackageVersionRange UpgradeRangeOf(SolutionProject project, PackageVersionRange range)
        => referencesMoved.TryGetValue(project, out var moved) && moved.Build is { } build && range.MinVersion == build ? new PackageVersionRange(moved.From) : range;

    // Pins the references of a project that NuGet restored on a newer version than they name to the nearest published build
    // that the code steps of its upgrade can run against (see PublishedBuilds.Order), restores it and checks that NuGet took
    // that build. Returns the build, or null when none fits: the project file is then as it was, and restored again.
    private PackageVersion? BindPublishedBuild(SolutionProject project, PendingCodeUpgrade pending, SubstitutedRestore substituted, PackageVersion below,
        Func<SolutionProject, bool> restore, PackageLoadParameters loadParameters, ILogger log)
    {
        if (substituted.Named is null)
            return null;
        var projectPath = project.FullPath.ToOSPath();
        var builds = PublishedBuilds.Order(ListVersions(projectPath, substituted.Sources, substituted.Package, log), pending.FromVersion, below);
        if (builds.Count == 0)
            return null;

        var projectText = File.ReadAllText(projectPath);
        var references = substituted.Named.ToString();
        foreach (var build in builds.Take(MaxBuildsTried))
        {
            if (!pending.Upgrader.PinProjectReferences(project.FullPath, references, build.ToString(), UpgradeBackup, log))
                break;
            references = build.ToString();
            if (!restore(project) || FindSubstitutedRestore(project, pending.Upgrader, loadParameters) is not null)
                continue;

            referencesMoved[project] = referencesMoved.TryGetValue(project, out var moved)
                ? moved with { Build = build }
                : new MovedReferences(pending.Upgrader, pending.FromVersion, projectText) { Build = build };
            log.Info($"No feed has [{substituted.Package}] [{substituted.Named}], the version the code of [{project.Name}] was written for: its code steps run against [{build}], a published build {(build.Version == pending.FromVersion.Version ? "of the same number" : "of a later number that its code steps still apply to")}.");
            return build;
        }

        if (File.ReadAllText(projectPath) != projectText)
        {
            File.WriteAllText(projectPath, projectText);
            restore(project);
        }
        return null;
    }

    // The versions of a package on the sources a project restores from; none from a source that can't be read
    private static List<PackageVersion> ListVersions(string projectPath, IReadOnlyList<PackageSource> sources, string packageId, ILogger log)
    {
        // The sources of the restore don't carry the credentials of the NuGet.config files
        var configured = new PackageSourceProvider(NuGet.Configuration.Settings.LoadDefaultSettings(Path.GetDirectoryName(projectPath))).LoadPackageSources().ToList();
        return Task.Run(async () =>
        {
            using var cacheContext = new SourceCacheContext();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var versions = new List<PackageVersion>();
            foreach (var source in sources)
            {
                try
                {
                    var repository = Repository.Factory.GetCoreV3(configured.FirstOrDefault(x => x.Source == source.Source) ?? source);
                    var resource = await repository.GetResourceAsync<FindPackageByIdResource>(timeout.Token);
                    var found = await resource.GetAllVersionsAsync(packageId, cacheContext, NuGet.Common.NullLogger.Instance, timeout.Token);
                    versions.AddRange(found.Select(x => x.ToPackageVersion()));
                }
                catch (Exception e)
                {
                    log.Verbose($"The versions of [{packageId}] on [{source.Source}] can't be listed: {e.Message}");
                }
            }
            return versions;
        }).GetAwaiter().GetResult();
    }
}
