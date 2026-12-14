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
    /// same number, newest first, then those above it and below <paramref name="below"/>, lowest first, then the older ones
    /// down to <paramref name="minimum"/>, newest first.
    /// </summary>
    /// <remarks>
    /// Every build of a number has the API that the gates of that number expect, and a build at or above the first gate of
    /// the code steps no longer has what they look for. An older build lacks the API of the numbers between, so the code
    /// that uses it doesn't bind there: every change made against it is to review. A local build (<c>-devN</c>) is never
    /// taken: it is of one checkout, and changes. A fork's build takes the builds of its tag, older ones included, and
    /// Stride's own only when the tag has none: the fork's number is the one of the Stride branch it merged, so Stride's build
    /// of that number has what the fork's code steps look for.
    /// </remarks>
    public static List<PackageVersion> Order(IEnumerable<PackageVersion> available, PackageVersion fromVersion, PackageVersion below, PackageVersion minimum)
    {
        var published = available.Where(x => !x.IsLocalBuild).Distinct().ToList();
        var tag = TagOf(fromVersion);
        var builds = published.Where(x => TagOf(x) == tag).ToList();
        if (tag is not null && builds.Count == 0)
            builds = [.. published.Where(x => TagOf(x) is null)];
        return [
            .. builds.Where(x => x.Version == fromVersion.Version).OrderDescending(),
            .. builds.Where(x => x.Version > fromVersion.Version && x.Version < below.Version).Order(),
            .. builds.Where(x => x.Version < fromVersion.Version && x >= minimum).OrderDescending(),
        ];
    }

    /// <summary>Whether <paramref name="build"/> is of an older number than <paramref name="fromVersion"/>.</summary>
    public static bool IsOlder(PackageVersion build, PackageVersion fromVersion) => build.Version < fromVersion.Version;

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
    // Each build tried is a restore: after these, the project is left as it was. A build that a pinned package doesn't have isn't tried.
    private const int MaxBuildsTried = 3;

    // A project's references that the load moved before the code pass, with the version the upgrade starts from and the
    // project file as it was: put back to the version of its record (see PutBackReferencesRaisedByHand), or pinned to a
    // published build of the version its code was written for (see BindPublishedBuild)
    private sealed record MovedReferences(PackageUpgrader Upgrader, PackageVersion From, string ProjectText)
    {
        // The published build the references name in place of From, or null when they name From
        public PackageVersion? Build { get; init; }

        // The references to packages that an older build doesn't have, left out of its restore, with the condition each had
        public IReadOnlyDictionary<string, string> LeftOut { get; init; } = new Dictionary<string, string>();
    }

    // A restore that didn't find the version of a package of an upgrader that the project names: no feed has it, and NuGet
    // restored a newer one with only a warning (NU1603), or none (NU1102, NU1101). With the sources the project restores from,
    // and its packages folders, which hold every build this computer restored.
    private sealed record MissingVersion(string Package, NuGetVersion? Named, NuGetVersion? Resolved, IReadOnlyList<PackageSource> Sources, IReadOnlyList<string> PackagesFolders)
    {
        // Whether a feed of the restore can't be read (NU1801), such as offline
        public bool FeedUnreadable { get; init; }

        // Why the code steps can't run, after published builds from one version to below another were looked for when given
        public UpgradeStop ToStop(PackageVersion? searchedFrom, PackageVersion? searchedBelow)
        {
            var searched = searchedFrom is null || searchedBelow is null ? "" : $", nor a published build {FormatWindow(searchedFrom.Version, searchedBelow.Version)}";
            if (FeedUnreadable)
            {
                return new UpgradeStop($"a feed it restores from can't be read, and the NuGet packages of this computer don't have {Package} {Named}, the version its code was written for{searched}",
                    "Upgrade again once the feeds can be read.");
            }
            var resolved = Resolved is null ? "" : $" (NuGet restored {Resolved} instead)";
            return new UpgradeStop($"no feed has {Package} {Named}, the version its code was written for{searched}{resolved}",
                $"Set its {Package} references to a version that a feed has{(Named is null ? "" : $", such as a release or a nightly build of {Number(Named.Version)}")}, then upgrade again.");
        }

        // The numbers from one up to the patch before another: "of 4.5.4", "from 4.0.0 to 4.5.9", or "from 1.0.0 to below 2.0.0"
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

    // Why the code steps of a pending upgrade can't run when no published build fits: the builds looked for are named
    private static UpgradeStop ToStop(MissingVersion missing, PendingCodeUpgrade pending, PackageVersion below)
        => missing.ToStop(pending.Upgrader.Attribute.PackageMinimumVersion, below);

    // A reference to a package of an upgrader as the upgrade reads it: at the version the code was written for, when the load
    // pinned the reference to a published build of it
    private PackageVersionRange UpgradeRangeOf(SolutionProject project, PackageVersionRange range)
        => referencesMoved.TryGetValue(project, out var moved) && moved.Build is { } build && range.MinVersion == build ? new PackageVersionRange(moved.From) : range;

    // Pins the references of a project whose restore didn't find the version they name to the nearest published build that the
    // code steps of its upgrade can run against (see PublishedBuilds.Order), restores it and checks that NuGet took that build.
    // A build of the number or above it that one of the pinned packages doesn't have is passed over without a restore, which would
    // only fail. Returns the build, or null when none fits: the project file is then as it was, and restored again.
    private PackageVersion? BindPublishedBuild(SolutionProject project, PendingCodeUpgrade pending, MissingVersion missing, PackageVersion below,
        Func<SolutionProject, bool> restore, PackageLoadParameters loadParameters, ILogger log)
    {
        if (missing.Named is null)
            return null;
        var projectPath = project.FullPath.ToOSPath();
        var builds = PublishedBuilds.Order(ListVersions(projectPath, missing, missing.Package, log), pending.FromVersion, below, pending.Upgrader.Attribute.PackageMinimumVersion);
        if (builds.Count == 0)
            return null;

        var projectText = File.ReadAllText(projectPath);
        var versions = new Dictionary<string, List<PackageVersion>>(StringComparer.OrdinalIgnoreCase);
        List<PackageVersion> VersionsOf(string packageId)
            => versions.TryGetValue(packageId, out var found) ? found : versions[packageId] = ListVersions(projectPath, missing, packageId, log);
        var tried = 0;
        foreach (var build in builds)
        {
            if (tried == MaxBuildsTried)
                break;
            WriteProjectText(projectPath, projectText);
            if (!pending.Upgrader.PinProjectReferences(project.FullPath, missing.Named.ToString(), build.ToString(), UpgradeBackup, log))
                break;
            var older = PublishedBuilds.IsOlder(build, pending.FromVersion);
            var leftOut = ReferencesWithoutBuild(projectPath, missing, build, leaveOut: older, VersionsOf, log);
            if (!older && leftOut.Count > 0)
            {
                log.Verbose($"[{build}] isn't restored for the code steps of [{project.Name}]: {string.Join(", ", leftOut.Keys.Select(x => $"[{x}]"))} {(leftOut.Count == 1 ? "doesn't" : "don't")} have it.");
                continue;
            }
            tried++;
            var restored = restore(project);
            if (FindMissingVersion(project, pending.Upgrader, loadParameters) is not null || !restored && FindPackagesLeftOut(project, pending.Upgrader, loadParameters) is null)
                continue;

            referencesMoved[project] = (referencesMoved.TryGetValue(project, out var moved) ? moved : new MovedReferences(pending.Upgrader, pending.FromVersion, projectText))
                with { Build = build, LeftOut = leftOut };
            // The API of another number isn't the one the code was written for: a warning, which keeps the window of the load open
            var message = older
                ? $"No feed has [{missing.Package}] [{missing.Named}], the version the code of [{project.Name}] was written for, nor a published build of that number or of a later one that its code steps still apply to: its references are restored at [{build}], an older build, for its code steps, and the upgrade report lists every change they make, to review.{(leftOut.Count > 0 ? $" Its references to {string.Join(", ", leftOut.Keys.Select(x => $"[{x}]"))}, which that build doesn't have, are left out of that restore." : "")}"
                : $"No feed has [{missing.Package}] [{missing.Named}], the version the code of [{project.Name}] was written for: its references are restored at [{build}], a published build {(build.Version == pending.FromVersion.Version ? "of the same number" : "of a later number that its code steps still apply to")}, for its code steps.";
            if (build.Version == pending.FromVersion.Version)
                log.Info(message);
            else
                log.Warning(message);
            return build;
        }

        if (File.ReadAllText(projectPath) != projectText)
        {
            WriteProjectText(projectPath, projectText);
            restore(project);
        }
        return null;
    }

    private void WriteProjectText(string projectPath, string text)
    {
        if (File.ReadAllText(projectPath) == text)
            return;
        File.WriteAllText(projectPath, text);
        ClearCachedProject(projectPath);
    }

    // The references pinned to a build whose packages don't have that build, such as a package that a later version added, with
    // the condition each had. With leaveOut, they are left out of the restore: each gets the condition false, and names the
    // version it named again.
    private static Dictionary<string, string> ReferencesWithoutBuild(string projectPath, MissingVersion missing, PackageVersion build, bool leaveOut,
        Func<string, List<PackageVersion>> versionsOf, ILogger log)
    {
        var leftOut = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var project = VSProjectHelper.LoadProject(projectPath);
        try
        {
            foreach (var reference in project.GetItems("PackageReference").Where(x => !x.IsImported && !string.Equals(x.EvaluatedInclude, missing.Package, StringComparison.OrdinalIgnoreCase)))
            {
                if (!PackageVersion.TryParse(reference.GetMetadataValue("Version"), out var version) || version != build
                    || versionsOf(reference.EvaluatedInclude).Contains(build))
                    continue;
                leftOut[reference.EvaluatedInclude] = reference.Xml.Condition;
                if (!leaveOut)
                    continue;
                reference.SetMetadataValue("Version", missing.Named!.ToString());
                reference.Xml.Condition = "false";
            }
            if (leaveOut && leftOut.Count > 0)
                VSProjectHelper.Save(project);
        }
        catch (Exception e)
        {
            log.Error($"Unable to find the references of [{Path.GetFileName(projectPath)}] whose packages don't have [{build}]{(leaveOut ? ", to leave them out of its restore" : "")}", e);
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }
        return leftOut;
    }

    // Puts back the references a project left out of the restore of an older build, once its code steps ran
    private void PutBackLeftOutReferences(SolutionProject project, ILogger log)
    {
        if (!referencesMoved.TryGetValue(project, out var moved) || moved.LeftOut.Count == 0)
            return;
        var projectPath = project.FullPath.ToOSPath();
        var msProject = VSProjectHelper.LoadProject(projectPath);
        try
        {
            foreach (var reference in msProject.Xml.Items.Where(x => x.ItemType == "PackageReference" && x.Condition == "false" && moved.LeftOut.ContainsKey(x.Include)))
                reference.Condition = moved.LeftOut[reference.Include];
            VSProjectHelper.Save(msProject);
        }
        catch (Exception e)
        {
            log.Error($"Unable to put back the references of [{project.Name}] that the restore of [{moved.Build}] left out: {string.Join(", ", moved.LeftOut.Keys)}", e);
        }
        finally
        {
            msProject.ProjectCollection.UnloadAllProjects();
            msProject.ProjectCollection.Dispose();
        }
        ClearCachedProject(projectPath);
        referencesMoved[project] = moved with { LeftOut = new Dictionary<string, string>() };
    }

    // The versions of a package on the sources a project restores from, and in its packages folders: a restore takes a version
    // there without reading the sources. None from a source that can't be read.
    private static List<PackageVersion> ListVersions(string projectPath, MissingVersion missing, string packageId, ILogger log)
    {
        var sources = missing.Sources;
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
            versions.AddRange(missing.PackagesFolders.SelectMany(folder => LocalFolderUtility.GetPackagesV3(folder, packageId, NuGet.Common.NullLogger.Instance)).Select(x => x.Identity.Version.ToPackageVersion()));
            return versions;
        }).GetAwaiter().GetResult();
    }
}
