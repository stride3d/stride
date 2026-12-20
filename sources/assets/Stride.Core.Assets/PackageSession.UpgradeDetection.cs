// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.ProjectModel;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Packages;

namespace Stride.Core.Assets;

partial class PackageSession
{
    /// <summary>
    /// Cheap scan for projects with a pending package upgrade that may carry source-code migrations.
    /// Reuses the cached MSBuild project (no restore) and the same upgrade-needed checks as
    /// <see cref="PreLoadPackageDependencies"/>: a <c>PackageReference</c> of the project, or of a project it references,
    /// whose declared version is below the upgrader's target. Returns one entry per (project, upgrader) for the projects whose
    /// upgrade was confirmed; the runner does the version-gate and only opens a workspace when source
    /// rules actually apply.
    /// </summary>
    private List<PendingCodeUpgrade> DetectPendingCodeUpgrades(ILogger log, PackageLoadParameters loadParameters)
    {
        var result = new List<PendingCodeUpgrade>();
        // The upgrades of each project scanned, or null when it is not upgraded
        var upgradesPerProject = new Dictionary<SolutionProject, List<(PendingCodeUpgrade Code, PendingPackageUpgrade Package)>?>();
        foreach (var project in Projects.OfType<SolutionProject>())
            Detect(project);
        // A revert of an unfinished upgrade put back the files the session read: no code is migrated, not even of the projects
        // confirmed before it
        return RevertedUnfinishedUpgrade is null ? result : [];

        // As in PreLoadPackageDependencies, a project gets the upgraders of the projects it references that it has no reference
        // of its own to: an executable gets Stride through its game library, and its code is migrated with the library's. Its
        // own references name the version its code was written for.
        List<(PendingCodeUpgrade Code, PendingPackageUpgrade Package)>? Detect(SolutionProject project)
        {
            if (upgradesPerProject.TryGetValue(project, out var detected))
                return detected;
            // Added first, so that a reference cycle ends here
            var upgrades = new List<(PendingCodeUpgrade Code, PendingPackageUpgrade Package)>();
            upgradesPerProject[project] = upgrades;

            // PreLoadPackageDependencies skips a project whose dependencies are ready, or whose upgrade already ended, so no
            // upgrade of it runs: this also saves an evaluation of every project when the references are loaded again
            if (project.FullPath is null || project.Package.State >= PackageState.DependenciesReady || IsUpgradeEnded(project.Package))
                return upgrades;
            var projectPath = project.FullPath.ToOSPath();
            if (!File.Exists(projectPath))
                return upgrades;

            Microsoft.Build.Evaluation.Project msProject;
            try
            {
                msProject = LoadOrGetCachedProject(projectPath, loadParameters);
            }
            catch (Exception e)
            {
                log.Verbose($"Code upgrade detection: could not load [{project.FullPath.GetFileName()}]: {e.Message}");
                return upgrades;
            }
            var sourceFiles = SourceFilesOf(msProject);

            var referencedUpgrades = new List<(PendingCodeUpgrade Code, PendingPackageUpgrade Package)>();
            foreach (var projectReference in msProject.GetItems("ProjectReference").ToList())
            {
                var projectFile = new UFile(Path.Combine(Path.GetDirectoryName(projectPath)!, projectReference.EvaluatedInclude));
                if (Projects.OfType<SolutionProject>().FirstOrDefault(x => x.FullPath == projectFile) is not { } referencedProject)
                    continue;

                // PreLoadPackageDependencies stops the upgrade of a project that references a project not upgraded
                if (Detect(referencedProject) is not { } upgradesOfReference)
                    return upgradesPerProject[project] = null;
                referencedUpgrades.AddRange(upgradesOfReference);
            }

            var ownUpgraders = new HashSet<PackageUpgrader>();
            foreach (var packageReference in msProject.GetItems("PackageReference"))
            {
                if (!packageReference.HasMetadata("Version")
                    || !PackageVersionRange.TryParse(packageReference.GetMetadataValue("Version"), out var referenceRange)
                    || UpgradeRangeOf(project, referenceRange) is not { MinVersion: not null } range)
                    continue;

                var upgrader = AssetRegistry.GetPackageUpgrader(packageReference.EvaluatedInclude);
                if (upgrader is null)
                    continue;
                ownUpgraders.Add(upgrader);
                var raisedByHandFrom = FindRaisedByHandFrom(project.Package, msProject, upgrader, range.MinVersion, loadParameters);
                // Already at/above the target, or below the minimum supported (the real upgrade path reports that).
                if ((range.MinVersion >= upgrader.Attribute.UpdatedVersionRange.MinVersion && raisedByHandFrom is null)
                    || range.MinVersion < upgrader.Attribute.PackageMinimumVersion)
                    continue;
                if (upgrades.Any(x => x.Code.Upgrader == upgrader))
                    continue;

                // The code rules bind against the packages the project references: those of the steps between its record and
                // its references don't run, and the report lists them as not run
                upgrades.Add((new PendingCodeUpgrade(upgrader, project.FullPath, range.MinVersion) { SourceFiles = sourceFiles },
                    new PendingPackageUpgrade(upgrader, new PackageDependency(packageReference.EvaluatedInclude, raisedByHandFrom is not null ? new PackageVersionRange(raisedByHandFrom) : range), null)
                    {
                        RaisedByHandTo = raisedByHandFrom is not null ? range.MinVersion : null,
                    }));
            }

            foreach (var (code, package) in referencedUpgrades)
            {
                if (!ownUpgraders.Contains(code.Upgrader) && !upgrades.Any(x => x.Code.Upgrader == code.Upgrader))
                    upgrades.Add((code with { ProjectFullPath = project.FullPath, SourceFiles = sourceFiles }, package));
            }

            if (upgrades.Count == 0)
                return upgrades;
            // The source migration writes user files, so it needs the same confirmation as the package upgrade.
            if (!PackageLoadParameters.ShouldUpgrade(RequestPackageUpgrade(project.Package, upgrades.Select(x => x.Package).ToList(), loadParameters, log)))
                return upgradesPerProject[project] = null;
            // Upgraded from its references raised by hand: its code steps run from them, and none runs when they are at the target
            if (UpgradesFromReferences(project.Package))
            {
                upgrades = upgrades.Select(x => x.Package.RaisedByHandTo is { } references ? (x.Code, Package: new PendingPackageUpgrade(x.Code.Upgrader, new PackageDependency(x.Package.Dependency.Name, new PackageVersionRange(references)), null)) : x)
                    .Where(x => x.Package.Dependency.Version.MinVersion < x.Code.Upgrader.Attribute.UpdatedVersionRange.MinVersion)
                    .ToList();
                upgradesPerProject[project] = upgrades;
            }
            result.AddRange(upgrades.Select(x => x.Code with { Report = UpgradeReport.GetOrAdd(x.Code.ProjectFullPath, x.Code.Upgrader, x.Package.Dependency.Version.MinVersion) }));
            return upgrades;
        }
    }

    // The C# files of a project, as its evaluation lists them: the code steps whose names they don't have don't run
    private static List<string> SourceFilesOf(Microsoft.Build.Evaluation.Project msProject)
        => msProject.GetItems("Compile").Select(x => x.GetMetadataValue("FullPath")).ToList();

    // The version the upgrade of the project starts from, when the project's references were raised by hand above it (a NuGet
    // update) up to at most the upgrader's target: its UpgradeFromVersions entry, else the version its record names. Null
    // when the references are at or below that version, or there is neither, or the user chose to upgrade the project from its
    // references. Gates compare the numbers, so only the number counts here too.
    private PackageVersion? FindRaisedByHandFrom(Package package, Microsoft.Build.Evaluation.Project msProject, PackageUpgrader upgrader, PackageVersion referenceVersion, PackageLoadParameters loadParameters)
    {
        if (referenceVersion.Version > upgrader.Attribute.UpdatedVersionRange?.MinVersion?.Version
            || UpgradesFromReferences(package)
            || (loadParameters.UpgradeFromVersions?.GetValueOrDefault(upgrader.Attribute.Name) ?? VSProjectHelper.GetUpgradeRecordVersion(msProject, upgrader.Attribute.Name)) is not { } from
            || !PackageVersion.TryParse(from, out var fromVersion))
            return null;
        return fromVersion.Version < referenceVersion.Version ? fromVersion : null;
    }

    // Puts back to the version of its record each reference raised by hand whose upgrade has code steps (see
    // PackageUpgrader.DowngradeProjectReferences), and returns these projects, to restore again: the upgrade from that version
    // then runs these steps against the packages the code was written for. Asks first, as it writes the project. A project whose
    // upgrade only has project steps stays on its references: they run on the new packages.
    private List<SolutionProject> PutBackReferencesRaisedByHand(IEnumerable<SolutionProject> projects, PackageLoadParameters loadParameters, ILogger log)
    {
        var putBack = new List<SolutionProject>();
        if (CodeUpgradeRunner.Instance is not { } codeUpgradeRunner)
            return putBack;
        foreach (var project in projects)
        {
            if (project.FullPath is null || !File.Exists(project.FullPath.ToOSPath()) || IsUpgradeEnded(project.Package))
                continue;
            var projectPath = project.FullPath.ToOSPath();
            Microsoft.Build.Evaluation.Project msProject;
            try
            {
                msProject = LoadOrGetCachedProject(projectPath, loadParameters);
            }
            catch (Exception)
            {
                // A project that can't be evaluated is left to its load to report
                continue;
            }

            foreach (var packageReference in msProject.GetItems("PackageReference").ToList())
            {
                if (AssetRegistry.GetPackageUpgrader(packageReference.EvaluatedInclude) is not { } upgrader
                    || !PackageVersionRange.TryParse(packageReference.GetMetadataValue("Version"), out var range) || range.MinVersion is null
                    || FindRaisedByHandFrom(project.Package, msProject, upgrader, range.MinVersion, loadParameters) is not { } from
                    || referencesMoved.ContainsKey(project)
                    || !codeUpgradeRunner.HasSourceMigrations([new PendingCodeUpgrade(upgrader, project.FullPath, from) { SourceFiles = SourceFilesOf(msProject) }]))
                    continue;

                var pending = new PendingPackageUpgrade(upgrader, new PackageDependency(packageReference.EvaluatedInclude, new PackageVersionRange(from)), null) { RaisedByHandTo = range.MinVersion };
                if (!PackageLoadParameters.ShouldUpgrade(RequestPackageUpgrade(project.Package, [pending], loadParameters, log)) || UpgradesFromReferences(project.Package))
                    break;

                var projectText = File.ReadAllText(projectPath);
                if (!upgrader.DowngradeProjectReferences(project.FullPath, from.ToString(), UpgradeBackup, log))
                {
                    log.Warning($"The package references of [{project.Name}] to [{packageReference.EvaluatedInclude}] were raised by hand to [{range.MinVersion}], and can't be put back to [{from}], the version its upgrade starts from: its upgrade runs on them, without its code steps between the two versions.");
                    break;
                }
                referencesMoved[project] = new MovedReferences(upgrader, from, projectText);
                putBack.Add(project);
                log.Info($"The package references of [{project.Name}] to [{packageReference.EvaluatedInclude}] were raised by hand to [{range.MinVersion}]: they are put back to [{from}], the version its upgrade starts from, so that the upgrade from there migrates its code.");
                break;
            }
        }
        return putBack;
    }

    // Writes back the project file of a project whose references this load moved, as it was before; returns the version its
    // upgrade started from, or null when they weren't moved
    private PackageVersion? UndoReferencesMoved(SolutionProject project)
    {
        if (!referencesMoved.Remove(project, out var moved))
            return null;
        var projectPath = project.FullPath.ToOSPath();
        File.WriteAllText(projectPath, moved.ProjectText);
        ClearCachedProject(projectPath);
        return moved.From;
    }

    // Upgraded from its references raised by hand: the steps between its record and them count as done by hand, and the record
    // moves up to them when the session saves, unless an upgrade from there moves it further
    private static void CountStepsDoneByHand(SolutionProject project, PackageUpgrader upgrader, PackageVersion references, PackageLoadParameters loadParameters, ILogger log)
    {
        log.Info($"Project [{project.Name}] is upgraded from its package references, raised by hand to [{upgrader.Attribute.Name}] [{references}]: the upgrade steps up to that version count as done by hand.");
        if (!loadParameters.RecordUpgradedVersions)
            return;
        project.UpgradedVersions[upgrader.Attribute.Name] = references.ToString();
        project.Package.IsDirty = true;
    }

    // Why the restore of a project can't serve the source migration of an upgrader, or null when it can: no feed has the
    // version of one of the upgrader's packages that the project names, and NuGet restored a newer one with only a warning
    // (NU1603), where the old symbols the code rules look for are gone, or none (NU1102, or NU1101 when no source that can be
    // read has the package, and the NuGet packages of this computer don't have that version).
    private MissingVersion? FindMissingVersion(SolutionProject project, PackageUpgrader upgrader, PackageLoadParameters loadParameters)
    {
        if (ReadAssetsFile(project, loadParameters) is not { } lockFile)
            return null;
        if (lockFile.LogMessages.FirstOrDefault(x => x.Code is (NuGet.Common.NuGetLogCode.NU1603 or NuGet.Common.NuGetLogCode.NU1102 or NuGet.Common.NuGetLogCode.NU1101)
            && x.LibraryId is { } id && AssetRegistry.GetPackageUpgrader(id) == upgrader)?.LibraryId is not { } package)
        {
            return null;
        }
        bool IsPackage(string name) => string.Equals(name, package, StringComparison.OrdinalIgnoreCase);
        var resolved = lockFile.Targets.SelectMany(x => x.Libraries).FirstOrDefault(x => IsPackage(x.Name))?.Version;
        // The project names it, or one of its packages depends on it
        var named = (lockFile.PackageSpec?.TargetFrameworks.SelectMany(x => x.Dependencies).Where(x => IsPackage(x.Name)).Select(x => x.LibraryRange.VersionRange?.MinVersion) ?? [])
            .Concat(lockFile.Targets.SelectMany(x => x.Libraries).SelectMany(x => x.Dependencies).Where(x => IsPackage(x.Id)).Select(x => x.VersionRange?.MinVersion))
            .FirstOrDefault(x => x is not null && x != resolved);
        var packagesFolders = lockFile.PackageSpec?.RestoreMetadata is { } metadata
            ? [.. new[] { metadata.PackagesPath }.Concat(metadata.FallbackFolders).Where(x => !string.IsNullOrEmpty(x))]
            : new List<string>();
        return new MissingVersion(package, named, resolved, lockFile.PackageSpec?.RestoreMetadata?.Sources.ToList() ?? [], packagesFolders)
        {
            FeedUnreadable = lockFile.LogMessages.Any(x => x.Code is NuGet.Common.NuGetLogCode.NU1801 or NuGet.Common.NuGetLogCode.NU1301),
        };
    }

    // The packages that the code steps of an upgrader run without, as the last restore of a project, which failed, couldn't find
    // them; null when it failed for another reason, or lacks a package they need
    private IReadOnlyList<string>? FindPackagesLeftOut(SolutionProject project, PackageUpgrader upgrader, PackageLoadParameters loadParameters)
        => FindMissingPackages(project, upgrader, loadParameters) is { Needed: [] } packages ? packages.LeftOut : null;

    // The packages that the last restore of a project, which failed, couldn't find (NU1101, NU1102, NU1103): those the code steps
    // of an upgrader need, its packages and those they depend on, such as Stride's packages for a plugin, and those they run
    // without. Null when the restore failed for another reason.
    private (IReadOnlyList<string> LeftOut, IReadOnlyList<string> Needed)? FindMissingPackages(SolutionProject project, PackageUpgrader upgrader, PackageLoadParameters loadParameters)
    {
        if (ReadAssetsFile(project, loadParameters) is not { } lockFile)
            return null;
        var errors = lockFile.LogMessages.Where(x => x.Level == NuGet.Common.LogLevel.Error).ToList();
        if (errors.Count == 0 || errors.Any(x => x.Code is not (NuGet.Common.NuGetLogCode.NU1101 or NuGet.Common.NuGetLogCode.NU1102 or NuGet.Common.NuGetLogCode.NU1103) || x.LibraryId is null))
            return null;
        var missing = errors.Select(x => x.LibraryId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // The packages of the upgrader, and all they depend on
        var libraries = lockFile.Targets.SelectMany(x => x.Libraries).GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toVisit = new Stack<string>(libraries.Keys.Concat(missing).Where(x => AssetRegistry.GetPackageUpgrader(x) == upgrader));
        while (toVisit.TryPop(out var name))
        {
            if (!needed.Add(name) || !libraries.TryGetValue(name, out var library))
                continue;
            foreach (var dependency in library.Dependencies)
                toVisit.Push(dependency.Id);
        }
        return ([.. missing.Where(x => !needed.Contains(x))], [.. missing.Where(needed.Contains)]);
    }

    // The version of a package of an upgrader that the last restore of a project resolved, or null
    private PackageVersion? RestoredBuildOf(SolutionProject project, PackageUpgrader upgrader, PackageLoadParameters loadParameters)
        => ReadAssetsFile(project, loadParameters)?.Targets.SelectMany(x => x.Libraries).FirstOrDefault(x => AssetRegistry.GetPackageUpgrader(x.Name) == upgrader)?.Version?.ToPackageVersion();

    // The assets file of the last restore of a project, or null without one; a project that can't be evaluated is left to its
    // load to report
    private LockFile? ReadAssetsFile(SolutionProject project, PackageLoadParameters loadParameters)
    {
        try
        {
            var assetsFile = LoadOrGetCachedProject(project.FullPath.ToOSPath(), loadParameters).GetPropertyValue("ProjectAssetsFile");
            return string.IsNullOrEmpty(assetsFile) || !File.Exists(assetsFile) ? null : new LockFileFormat().Read(assetsFile);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
