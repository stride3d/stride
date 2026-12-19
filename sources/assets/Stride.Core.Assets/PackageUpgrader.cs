// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Core.IO;

namespace Stride.Core.Assets;

/// <summary>
/// Offers a way for package to upgrade dependent packages.
/// For example, if you write package A and Game1 depends on it, you might want to offer a new version of package A that would automatically perform some upgrades on Game1.
/// </summary>
public abstract class PackageUpgrader
{
    public PackageUpgraderAttribute Attribute { get; internal set; } = null!; // note: set right after being intialized

    /// <summary>
    /// Gets what opening a project that references the upgraded package at <paramref name="version"/> does with this upgrader.
    /// </summary>
    public ProjectVersionStatus CheckVersion(PackageVersion version)
    {
        var editorVersion = Attribute.UpdatedVersionRange!.MinVersion!;
        if (version == editorVersion)
            return ProjectVersionStatus.Current;
        // A local build's label (dev15) compares as text with the other's (beta, nightly.20261216.59): no build is newer
        if (version.Version == editorVersion.Version && (version.IsLocalBuild || editorVersion.IsLocalBuild))
            return ProjectVersionStatus.Switch;
        if (version > editorVersion)
            return PackageSession.IsVersionSwitch(version, editorVersion) ? ProjectVersionStatus.Downgrade : ProjectVersionStatus.TooNew;
        return version < Attribute.PackageMinimumVersion ? ProjectVersionStatus.TooOld : ProjectVersionStatus.Upgrade;
    }

    /// <summary>
    /// The MSBuild item in which a project records, for each upgrader, the version it last moved the project to: its
    /// <c>Include</c> is the <see cref="PackageUpgraderAttribute.Name"/> of the upgrader, its <c>Version</c> the version.
    /// </summary>
    /// <remarks>
    /// The session writes the record of an upgrader when it saves a project whose upgrade by that upgrader completed,
    /// after everything else of the upgrade.
    /// </remarks>
    public const string UpgradeRecordItem = "StrideUpgradeRecord";

    /// <summary>
    /// The metadata of an <see cref="UpgradeRecordItem"/> that lists, separated by <c>;</c>, the IDs of the steps an upgrade
    /// kept after a failure left to finish by hand. No upgrade runs on the project while it is set: the user removes it once
    /// these steps are done ("Mark as finished" in Game Studio, <c>stride upgrade --mark-finished</c>), or once they are run again
    /// and done (see <see cref="RetrySteps"/>).
    /// </summary>
    public const string UnfinishedMetadata = "Unfinished";

    /// <summary>
    /// The metadata of an <see cref="UpgradeRecordItem"/> that names, relative to the project, the backup folder of the upgrade
    /// when it left items to do by hand: reverting the upgrade (Revert in Game Studio, <c>stride upgrade --revert</c>) puts back
    /// from it every file the upgrade and its retries changed (see <see cref="PackageSession.RevertUpgrades"/>). Game Studio
    /// removes it, with the backup, when it removes the <see cref="UpgradeReportWriter.FileName"/> of the solution.
    /// </summary>
    public const string BackupMetadata = "Backup";

    /// <summary>
    /// The steps the upgrader runs on a project upgraded from <paramref name="fromVersion"/>, in the order they run, for the
    /// <see cref="UpgradeReport"/>. Empty by default: an upgrader without declared steps reports only its failures.
    /// </summary>
    public virtual IReadOnlyList<UpgradeStepInfo> GetUpgradeSteps(PackageVersion fromVersion) => [];

    /// <summary>
    /// Runs again, in the order they run in an upgrade, the steps of the whole project among the steps an upgrade of the project
    /// kept unfinished, and reports them in <paramref name="report"/>. Code steps don't run again: they read the API of the version
    /// the project was upgraded from. Runs none by default.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="project">The project, at the version the upgrade moved it to.</param>
    /// <param name="report">The report of the steps left, made by <see cref="UpgradeReport.AddRetry"/>.</param>
    /// <param name="log">The log.</param>
    public virtual void RetrySteps(PackageSession session, SolutionProject project, UpgraderReport report, ILogger log)
    {
    }

    /// <summary>
    /// Whether <see cref="RetrySteps"/> runs the step with this ID again. None by default.
    /// </summary>
    /// <param name="id">The ID of a step, e.g. <c>Stride-4.5.0-P2</c>.</param>
    public virtual bool CanRetryStep(string id) => false;

    /// <summary>
    /// Puts back to <paramref name="fromVersion"/> the references of a project raised by hand above the version its last upgrade
    /// recorded (a NuGet update), before its restore, so that the upgrade from that version runs its code steps against the packages
    /// the code was written for. Returns false by default: the upgrade then runs on the references as they are, and its code steps
    /// between the two versions don't run.
    /// </summary>
    /// <param name="projectFullPath">The project file.</param>
    /// <param name="fromVersion">The version the record names, suffix included, e.g. <c>4.5.4-beta</c>.</param>
    /// <param name="backup">The upgrade backup, which gets the project file before it is written; <c>null</c> for none.</param>
    /// <param name="log">The log.</param>
    /// <returns>Whether every reference of the upgrader's packages that the project file names is now at <paramref name="fromVersion"/>; nothing is written otherwise.</returns>
    public virtual bool DowngradeProjectReferences(UFile projectFullPath, string fromVersion, UpgradeBackup? backup, ILogger log) => false;

    /// <summary>
    /// Sets to <paramref name="version"/> the references of a project to the upgrader's packages that name
    /// <paramref name="fromVersion"/>, which no feed has, so that the code steps of its upgrade run against a published build.
    /// </summary>
    /// <param name="projectFullPath">The project file.</param>
    /// <param name="fromVersion">The version the references name, suffix included, e.g. <c>4.5.4-dev14</c>.</param>
    /// <param name="version">The published build, e.g. <c>4.5.4-nightly.20261117.80</c>.</param>
    /// <param name="backup">The upgrade backup, which gets the project file before it is written; <c>null</c> for none.</param>
    /// <param name="log">The log.</param>
    /// <returns>Whether references were set; false when the project file names none, or one is set in an imported file.</returns>
    public virtual bool PinProjectReferences(UFile projectFullPath, string fromVersion, string version, UpgradeBackup? backup, ILogger log)
        => SetPackageReferences(projectFullPath, x => Attribute.PackageNames.Contains(x, StringComparer.OrdinalIgnoreCase), fromVersion, version, backup, log);

    /// <summary>
    /// Sets to <paramref name="version"/> the references of a project to the packages <paramref name="isPackage"/> takes that
    /// name <paramref name="fromVersion"/>, as <see cref="PinProjectReferences"/> does.
    /// </summary>
    protected static bool SetPackageReferences(UFile projectFullPath, Func<string, bool> isPackage, string fromVersion, string version, UpgradeBackup? backup, ILogger log)
    {
        var from = new PackageVersion(fromVersion);
        var projectPath = projectFullPath.ToOSPath();
        try
        {
            var project = VSProjectHelper.LoadProject(projectPath);
            try
            {
                var references = project.GetItems("PackageReference")
                    .Where(x => isPackage(x.EvaluatedInclude) && PackageVersion.TryParse(x.GetMetadataValue("Version"), out var referenceVersion) && referenceVersion == from)
                    .ToList();
                // A reference set in an imported file (Directory.Build.props) is shared with other projects
                if (references.Count == 0 || references.Any(x => x.IsImported || x.GetMetadata("Version").IsImported))
                    return false;

                foreach (var reference in references)
                    reference.SetMetadataValue("Version", version).Xml.ExpressedAsAttribute = true;
                backup?.Snapshot(projectPath);
                VSProjectHelper.Save(project);
                return true;
            }
            finally
            {
                project.ProjectCollection.UnloadAllProjects();
                project.ProjectCollection.Dispose();
            }
        }
        catch (Exception e)
        {
            log.Error($"Unable to set the package references of [{Path.GetFileName(projectPath)}] from version [{fromVersion}] to [{version}]", e);
            return false;
        }
    }

    /// <summary>
    /// Performs a preprocessing step of package migration, before assembly references are loaded.
    /// </summary>
    /// <param name="loadParameters">The load parameters.</param>
    /// <param name="session">The session.</param>
    /// <param name="log">The log.</param>
    /// <param name="dependentPackage">The source package.</param>
    /// <param name="dependency">The dependency.</param>
    /// <param name="dependencyPackage">The dependency package.</param>
    /// <returns></returns>
    public virtual bool UpgradeBeforeAssembliesLoaded(PackageLoadParameters loadParameters, PackageSession session, ILogger log, Package dependentPackage, PackageDependency dependency, Package dependencyPackage)
    {
        return true;
    }

    /// <summary>
    /// Performs the package migration, before assets are loaded
    /// </summary>
    /// <param name="loadParameters">The load parameters.</param>
    /// <param name="session">The session.</param>
    /// <param name="log">The log.</param>
    /// <param name="dependentPackage">The source package.</param>
    /// <param name="dependency">The dependency.</param>
    /// <param name="dependencyPackage">The dependency package.</param>
    /// <param name="assetFiles">The asset files.</param>
    /// <returns></returns>
    public abstract bool Upgrade(PackageLoadParameters loadParameters, PackageSession session, ILogger log, Package dependentPackage, PackageDependency dependency, Package dependencyPackage, IList<PackageLoadingAssetFile> assetFiles);

    /// <summary>
    /// Performs the second step of package migration, after assets have been loaded.
    /// </summary>
    /// <param name="loadParameters">The load parameters.</param>
    /// <param name="session">The session.</param>
    /// <param name="log">The log.</param>
    /// <param name="dependentPackage">The source package.</param>
    /// <param name="dependency">The dependency.</param>
    /// <param name="dependencyPackage">The dependency package.</param>
    /// <param name="dependencyVersionBeforeUpdate">The version before the update.</param>
    /// <returns></returns>
    public virtual bool UpgradeAfterAssetsLoaded(PackageLoadParameters loadParameters, PackageSession session, ILogger log, Package dependentPackage, PackageDependency dependency, Package dependencyPackage, PackageVersionRange dependencyVersionBeforeUpdate)
    {
        return true;
    }
}
