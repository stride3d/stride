// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Core.IO;

namespace Stride.Core.Assets;

partial class PackageSession
{
    // The answer for every package not asked yet, once one answer was given for all: Upgrade, DoNotUpgrade or UpgradeFromReferences
    private PackageUpgradeRequestedAnswer? answerForAllPackages;
    private readonly Dictionary<Package, PackageUpgradeRequestedAnswer> packageUpgradeAnswers = [];
    // Whether each package may be upgraded as far as an earlier upgrade kept unfinished goes
    private readonly Dictionary<Package, bool> unfinishedUpgradeAnswers = [];
    // A retry makes the backup of the upgrade it continues the session's: a save meanwhile would back up its files there
    private readonly Lock retryLock = new();

    /// <summary>
    /// The copy-on-write backup armed for an in-place upgrade (see <see cref="PackageLoadParameters.BackupBeforeUpgrade"/>),
    /// or <c>null</c> when no backup is requested. The upgrade write points call <see cref="UpgradeBackup.Snapshot"/>
    /// on it before overwriting a file.
    /// </summary>
    public UpgradeBackup? UpgradeBackup { get; private set; }

    /// <summary>
    /// What the revert of an unfinished upgrade answered during the load did (see <see cref="UnfinishedUpgradeAnswer.Revert"/>),
    /// or <c>null</c>: the session holds files that are no longer there, and must be loaded again.
    /// </summary>
    public UpgradeRevert? RevertedUnfinishedUpgrade { get; private set; }

    /// <summary>
    /// What the upgrades of the session did to each project: the steps of each upgrader with their status. Empty when no
    /// project was upgraded.
    /// </summary>
    public UpgradeReport UpgradeReport { get; } = new();

    // Why the source-code migration pre-pass stops the upgrade of a project before anything is written, by project, or of
    // every project when it could not tell which
    private readonly Dictionary<SolutionProject, UpgradeStop> stoppedUpgrades = [];
    private UpgradeStop? stoppedSessionUpgrade;

    // The packages whose upgrade failed or was stopped, and those not upgraded by choice (refused, or held by an unfinished
    // upgrade): the projects that reference them are not upgraded
    private readonly HashSet<Package> failedUpgrades = [];
    private readonly HashSet<Package> refusedUpgrades = [];

    // The projects whose references this load moved before the code pass (see MovedReferences)
    private readonly Dictionary<SolutionProject, MovedReferences> referencesMoved = [];

    // Returns true when the upgrade of a project can't go on. When it was stopped by the source-code migration pre-pass, or a
    // project it references failed its upgrade, the package fails its upgrade too, and the report of the project says why. When
    // a project it references is not upgraded by choice, it is not upgraded either, as if refused: nothing failed.
    private bool IsUpgradeStopped(SolutionProject project, IEnumerable<PendingPackageUpgrade> pendingPackageUpgrades, ILogger log)
    {
        var stop = stoppedSessionUpgrade ?? stoppedUpgrades.GetValueOrDefault(project);
        if (stop is null && project.ReferencedProjects.FirstOrDefault(x => failedUpgrades.Contains(x.Package)) is { } failedReference)
            stop = StoppedByReference(failedReference);
        if (stop is null && project.ReferencedProjects.FirstOrDefault(x => refusedUpgrades.Contains(x.Package)) is { } refusedReference)
        {
            log.Warning($"[{project.Name}] is not upgraded: the project it references, [{refusedReference.Name}], is not upgraded.");
            refusedUpgrades.Add(project.Package);
            return true;
        }
        if (stop is null)
            return false;

        log.Error($"The upgrade of [{project.Name}] stopped before changing anything: {stop}");
        foreach (var pending in pendingPackageUpgrades)
            ReportOf(this, project.Package, pending);
        if (project.FullPath is not null && UpgradeReport.FindProject(project.FullPath) is { } report)
            report.Stop = stop;
        failedUpgrades.Add(project.Package);
        return true;
    }

    private static UpgradeStop StoppedByReference(SolutionProject reference) => new($"the project it references, {reference.Name}, could not be upgraded");

    // Stops the upgrade of the projects that reference a project whose upgrade the source-code migration pre-pass stopped, directly
    // or not, before their code steps run: IsUpgradeStopped would stop them once their references load
    private void StopUpgradesOfProjectsReferencingStopped(PackageLoadParameters loadParameters)
    {
        var projects = Projects.OfType<SolutionProject>().Where(x => x.FullPath is not null && File.Exists(x.FullPath.ToOSPath())).ToList();
        for (var anyStopped = true; anyStopped;)
        {
            anyStopped = false;
            foreach (var project in projects.Where(x => !stoppedUpgrades.ContainsKey(x)))
            {
                if (ReferencedProjectsOf(project).FirstOrDefault(stoppedUpgrades.ContainsKey) is not { } stopped)
                    continue;
                stoppedUpgrades[project] = StoppedByReference(stopped);
                anyStopped = true;
            }
        }

        IEnumerable<SolutionProject> ReferencedProjectsOf(SolutionProject project)
        {
            var projectPath = project.FullPath.ToOSPath();
            Microsoft.Build.Evaluation.Project msProject;
            try
            {
                msProject = LoadOrGetCachedProject(projectPath, loadParameters);
            }
            catch (Exception)
            {
                // Its load reports it
                return [];
            }
            return msProject.GetItems("ProjectReference")
                .Select(x => new UFile(Path.Combine(Path.GetDirectoryName(projectPath)!, x.EvaluatedInclude)))
                .Select(file => projects.FirstOrDefault(x => x.FullPath == file))
                .OfType<SolutionProject>()
                .ToList();
        }
    }

    // The report of an upgrader on the project of a package, added when its upgrade starts; null for a package without project
    private static UpgraderReport? ReportOf(PackageSession session, Package package, PendingPackageUpgrade pending)
        => package.Container is SolutionProject { FullPath: { } path } && pending.Dependency.Version?.MinVersion is { } fromVersion
            ? session.UpgradeReport.GetOrAdd(path, pending.PackageUpgrader, fromVersion)
            : null;

    // The dependency phase already processed this package without making its dependencies ready: its upgrade failed, was
    // stopped or was refused. A later load of the missing references must not upgrade any part of it.
    private bool IsUpgradeEnded(Package package) => pendingPackageUpgradesPerPackage.ContainsKey(package) && package.State < PackageState.DependenciesReady;

    // Ends the upgrade of the projects this load upgraded when a step of a whole project failed, as the front-end answers.
    // Then logs what the upgrade did, the steps one line each (verbose when all are done). The upgrade-report.md of the
    // projects (see UpgradeReportWriter.FindOwner) gets the upgrade when it left something to do by hand, or when the file is
    // already there; the report of a reverted upgrade goes in the backup folder instead, with the files it explains.
    // upgrade-report.md is not in the backup: putting the files back keeps it.
    private void PublishUpgradeReports(ILogger log, PackageLoadParameters? loadParameters)
    {
        var time = DateTime.Now;
        EndFailedUpgrades(loadParameters, log);
        // As the upgrade left the files so far, for a revert to tell which changed since; the save of the session records the rest
        UpgradeBackup?.RecordState();

        var published = UpgradeReport.Projects.Where(x => !x.IsPublished).ToList();
        foreach (var project in published)
        {
            project.IsPublished = true;
            // A retry that backed up in the backup of its own upgrade named it already
            project.BackupFolder ??= UpgradeBackup?.FolderPath;

            var hasLeftovers = HasLeftovers(project);
            log.Info($"{project.ProjectFullPath.GetFileName()}: {UpgradeReportWriter.FormatSummary(project)}");
            foreach (var line in UpgradeReportWriter.FormatStepLines(project))
            {
                if (hasLeftovers)
                    log.Info(line);
                else
                    log.Verbose(line);
            }
        }

        foreach (var group in published.Where(x => x.Outcome != UpgradeOutcome.Reverted).GroupBy(x => UpgradeReportWriter.FindOwner(x.ProjectFullPath.ToOSPath()), StringComparer.OrdinalIgnoreCase))
        {
            var reportPath = UpgradeReportWriter.GetPath(group.Key);
            try
            {
                var existingText = File.Exists(reportPath) ? File.ReadAllText(reportPath) : null;
                var hasLeftovers = group.Any(HasLeftovers);
                if (!hasLeftovers && existingText is null)
                    continue;
                File.WriteAllText(reportPath, UpgradeReportWriter.AddUpgrade(existingText, group.Key, [.. group], time));
                if (hasLeftovers)
                    log.Warning(group.Where(HasLeftovers).All(x => x.Stop is not null && x.Outcome == UpgradeOutcome.Completed)
                        ? $"The upgrade of [{Path.GetFileName(group.Key)}] stopped before changing anything: see why in [{reportPath}]."
                        : $"The upgrade of [{Path.GetFileName(group.Key)}] left items to do by hand: see [{reportPath}].");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Error($"Could not write the upgrade report [{reportPath}]", ex);
            }
        }

        var reverted = published.Where(x => x.Outcome == UpgradeOutcome.Reverted).ToList();
        if (reverted.Count == 0 || UpgradeBackup is null)
            return;
        var inputPath = HasSolution ? SolutionPath.ToOSPath() : reverted[0].ProjectFullPath.ToOSPath();
        try
        {
            var revertedReportPath = UpgradeBackup.WriteFile(UpgradeReportWriter.FileName, UpgradeReportWriter.FormatUpgrade(reverted, inputPath, time));
            log.Warning($"The upgrade is reverted: see why in [{revertedReportPath}].");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Error("Could not write the report of the reverted upgrade in the backup folder", ex);
        }

        static bool HasLeftovers(ProjectUpgradeReport project) => project.HasLeftovers || project.Outcome != UpgradeOutcome.Completed || project.Stop is not null;
    }

    // The title of the item of a revert that could not put every file back, which the projects record as unfinished
    private const string PutFilesBackTitle = "Put the files back as they were";

    // A solution stays on one version: when a step of a whole project failed, the upgrade of the session ends as one. Revert (the
    // default) puts back every file the upgrade changed, in every project; keep (also without a backup to put them back from)
    // leaves the files as the upgrade left them, and each failed project that changed records the steps it left. Nothing of a
    // failed or reverted upgrade that is still in memory is saved.
    private void EndFailedUpgrades(PackageLoadParameters? loadParameters, ILogger log)
    {
        var failed = UpgradeReport.Projects
            .Where(x => !x.IsPublished && x.Outcome == UpgradeOutcome.Completed)
            .Select(report => (Report: report, Project: ProjectOf(report)))
            .Where(x => x.Project is not null && failedUpgrades.Contains(x.Project.Package))
            .Select(x => (x.Report, Project: x.Project!))
            .ToList();
        if (failed.Count == 0)
            return;
        foreach (var (_, project) in failed)
            ForgetUpgradeChanges(project.Package);

        // The projects an earlier load upgraded, such as before a project was added, keep their upgrade, which the session holds:
        // the backup still has their files until the session is saved
        var earlier = UpgradeReport.Projects.Where(x => x.IsPublished).Select(ProjectOf).OfType<SolutionProject>().ToList();
        bool IsOfThisLoad(string path) => !earlier.Any(project => IsFileOf(project, path));

        // Without a backup, a project changed when a step ran or changed a file
        var changed = failed.Where(x => UpgradeBackup?.HasChanges(path => IsFileOf(x.Project, path))
            ?? x.Report.Upgraders.SelectMany(upgrader => upgrader.Steps).Any(step => step.ChangedFiles.Count > 0 || step.Status is UpgradeStepStatus.Done or UpgradeStepStatus.Partial)).ToList();
        if (!(UpgradeBackup?.HasChanges(IsOfThisLoad) ?? changed.Count > 0))
            return;

        var names = string.Join(", ", failed.Select(x => $"[{x.Project.Name}]"));
        var answer = UpgradeBackup is null ? PackageUpgradeFailedAnswer.Keep : loadParameters?.PackageUpgradeFailed?.Invoke(failed.Select(x => x.Report).ToList()) ?? PackageUpgradeFailedAnswer.Revert;
        if (answer == PackageUpgradeFailedAnswer.Keep)
        {
            // A project stopped by a project it references changed nothing, but its steps are left: they run on a retry, as the
            // projects it references are no longer upgraded
            var stopped = failed.Where(x => x.Report.Stop is not null);
            foreach (var (report, project) in changed.Union(stopped))
            {
                // A part of the upgrade that is not a declared step is named by its title
                RecordUnfinished(project, report, x => x.ToVersion!, x => x.Steps.Where(step => step.Status is UpgradeStepStatus.Failed or UpgradeStepStatus.NotRun).Select(step => step.Id ?? step.Title), UpgradeBackup?.FolderPath, log);
                report.Outcome = UpgradeOutcome.Kept;
            }
            log.Warning(UpgradeBackup is null
                ? $"The upgrade of {names} failed, and there is no backup to put the files back from: they are kept as the upgrade left them. Finish the items left by hand, or restore the files from version control, then mark the upgrade as finished."
                : $"The upgrade of {names} failed, and the files are kept as the upgrade left them: finish the items left by hand, then mark the upgrade as finished.");
            return;
        }

        var upgraded = UpgradeReport.Projects.Where(x => !x.IsPublished && x.Upgraders.Any(upgrader => upgrader.ToVersion is not null)).ToList();
        foreach (var report in upgraded)
        {
            if (ProjectOf(report) is { } project)
            {
                ForgetUpgradeChanges(project.Package);
                project.UpgradedVersions.Clear();
            }
            report.Outcome = UpgradeOutcome.Reverted;
        }

        var notBack = UpgradeBackup!.Restore(IsOfThisLoad);
        if (notBack.Count == 0)
        {
            log.Warning($"The upgrade of {names} failed: every file the upgrade changed, in every project, is put back as it was. Fix the errors above and upgrade again.");
            return;
        }

        // The projects are between two versions: no upgrade runs on them before the user put the files back and says so
        foreach (var report in upgraded)
        {
            var directory = report.ProjectFullPath.GetFullDirectory().ToOSPath();
            report.Upgraders.FirstOrDefault()?.AddFailure(PutFilesBackTitle, $"{notBack.Count} file(s) could not be put back: {string.Join(", ", notBack.Select(x => Path.GetRelativePath(directory, x)))}. Their copies are under {UpgradeBackup.FolderPath}.");
            if (ProjectOf(report) is { } project)
                RecordUnfinished(project, report, x => x.FromVersion, _ => [PutFilesBackTitle], UpgradeBackup.FolderPath, log);
            report.Outcome = UpgradeOutcome.PartlyReverted;
        }
        log.Error($"The upgrade of {names} failed, and {notBack.Count} of the files it changed could not be put back as they were: copy them from [{UpgradeBackup.FolderPath}], then mark the upgrade as finished.");

        SolutionProject? ProjectOf(ProjectUpgradeReport report) => Projects.OfType<SolutionProject>().FirstOrDefault(x => x.FullPath == report.ProjectFullPath);
    }

    // Whether a file is under the folder of the project, and not under the folder of another project of the session in it
    private bool IsFileOf(SolutionProject project, string path)
    {
        var directory = project.FullPath.GetFullDirectory().ToOSPath();
        return IsUnder(path, directory) && !Projects.OfType<SolutionProject>()
            .Where(x => x != project && x.FullPath is not null)
            .Select(x => x.FullPath.GetFullDirectory().ToOSPath())
            .Any(other => IsUnder(other, directory) && IsUnder(path, other));

        static bool IsUnder(string path, string directory)
            => path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // Records in the project each upgrader of the report at a version, with the steps it left to finish by hand and the backup
    // that puts the files back
    private void RecordUnfinished(SolutionProject project, ProjectUpgradeReport report, Func<UpgraderReport, PackageVersion> version, Func<UpgraderReport, IEnumerable<string>> unfinished, string? backupFolder, ILogger log)
    {
        foreach (var upgrader in report.Upgraders.Where(x => x.ToVersion is not null))
        {
            try
            {
                VSProjectHelper.SetUpgradeRecord(project.FullPath.ToOSPath(), upgrader.Name, version(upgrader).ToString(), UpgradeBackup, unfinished(upgrader).ToList(), backupFolder);
            }
            catch (Exception ex)
            {
                log.Error($"Could not record in [{project.FullPath.GetFileName()}] that the [{upgrader.Name}] upgrade is unfinished", ex);
            }
        }
    }

    // The upgrade of the package stopped: what it changed in memory is not saved
    private static void ForgetUpgradeChanges(Package package)
    {
        package.IsDirty = false;
        foreach (var asset in package.Assets)
            asset.IsDirty = false;
        package.Assets.IsDirty = false;
    }

    // Constructs the copy-on-write upgrade backup the first time an upgrade-enabled load runs, mirroring the
    // solution directory (with no solution, the project's directory, or the package's for a bare .sdpkg).
    private void ArmUpgradeBackup(PackageLoadParameters loadParameters, ILogger log)
    {
        if (!loadParameters.BackupBeforeUpgrade || UpgradeBackup is not null)
            return;

        var root = HasSolution
            ? Path.GetDirectoryName(SolutionPath.ToOSPath())
            : Projects.Select(x => x is SolutionProject project ? project.FullPath : x.Package.FullPath)
                .Where(x => x is not null)
                .Select(x => Path.GetDirectoryName(x.ToOSPath()))
                .FirstOrDefault();
        if (!string.IsNullOrEmpty(root))
            UpgradeBackup = new UpgradeBackup(root, DateTime.Now, log);
    }

    /// <summary>
    /// Disarms the upgrade backup so subsequent saves no longer snapshot files, once it recorded the state the upgrade left them in
    /// (see <see cref="UpgradeBackup.RecordState"/>). <see cref="Save"/> does this
    /// automatically after persisting an upgrade; a front-end also calls it for a clean load where no save runs.
    /// </summary>
    public void DisarmUpgradeBackup()
    {
        UpgradeBackup?.RecordState();
        UpgradeBackup = null;
    }

    // Asks the front-end at most once per package whether to upgrade it. Every upgrade step (source migration,
    // project references, assets) goes through here, so nothing is written before the user has answered.
    private PackageUpgradeRequestedAnswer RequestPackageUpgrade(Package package, IList<PendingPackageUpgrade> pendingPackageUpgrades, PackageLoadParameters loadParameters, ILogger log)
    {
        // A cancelled load asks nothing more and upgrades nothing more: its session is dropped
        if (loadParameters.CancelToken is { IsCancellationRequested: true })
            return PackageUpgradeRequestedAnswer.DoNotUpgrade;
        if (!ContinueUnfinishedUpgrade(package, upgradePending: true, loadParameters, log))
            return PackageUpgradeRequestedAnswer.DoNotUpgrade;

        // An answer given earlier holds also for a later load without the question (the load of the missing references)
        if (GivenAnswer(package) is { } given)
            return given;
        if (loadParameters.PackageUpgradeRequested is null)
            return PackageUpgradeRequestedAnswer.Upgrade;

        var answer = loadParameters.PackageUpgradeRequested(package, pendingPackageUpgrades);
        packageUpgradeAnswers[package] = answer;
        answerForAllPackages = answer switch
        {
            PackageUpgradeRequestedAnswer.UpgradeAll => PackageUpgradeRequestedAnswer.Upgrade,
            PackageUpgradeRequestedAnswer.DoNotUpgradeAny => PackageUpgradeRequestedAnswer.DoNotUpgrade,
            PackageUpgradeRequestedAnswer.UpgradeAllFromReferences => PackageUpgradeRequestedAnswer.UpgradeFromReferences,
            _ => null,
        };

        // The callback may have opted out of the backup (e.g. the GameStudio dialog's checkbox).
        if (!loadParameters.BackupBeforeUpgrade)
            DisarmUpgradeBackup();

        return answer;
    }

    // The answer given for the package, else for every package not asked yet, or null when none was. Once a revert put back the
    // files the session read, no package is upgraded.
    private PackageUpgradeRequestedAnswer? GivenAnswer(Package package)
        => RevertedUnfinishedUpgrade is not null ? PackageUpgradeRequestedAnswer.DoNotUpgrade
            : packageUpgradeAnswers.TryGetValue(package, out var answer) ? answer
            : answerForAllPackages;

    // Whether the user chose to upgrade the package from the versions its references were raised to by hand, not from its
    // upgrade record
    private bool UpgradesFromReferences(Package package)
        => GivenAnswer(package) is PackageUpgradeRequestedAnswer.UpgradeFromReferences or PackageUpgradeRequestedAnswer.UpgradeAllFromReferences;

    // Whether the package may be upgraded, as far as an earlier upgrade kept unfinished goes: none is recorded, or its steps run
    // again until none is left, or it is marked as finished. The front-end is asked only when an upgrade of the package is
    // pending, which the unfinished upgrade stops; otherwise its steps run again only when the load parameters ask for it, and the
    // project loads as it is. Once per package. Once a revert put back the files the session read, no package is upgraded.
    private bool ContinueUnfinishedUpgrade(Package package, bool upgradePending, PackageLoadParameters loadParameters, ILogger log)
    {
        if (unfinishedUpgradeAnswers.TryGetValue(package, out var mayUpgrade))
            return mayUpgrade;
        if (RevertedUnfinishedUpgrade is not null)
            return unfinishedUpgradeAnswers[package] = false;
        if (package.Container is not SolutionProject { FullPath: { } projectPath } project || !File.Exists(projectPath.ToOSPath()))
            return unfinishedUpgradeAnswers[package] = true;

        var unfinished = VSProjectHelper.GetUnfinishedUpgrades(LoadOrGetCachedProject(projectPath.ToOSPath(), loadParameters));
        if (unfinished.Count == 0)
            return unfinishedUpgradeAnswers[package] = true;

        var steps = DescribeUnfinishedSteps(unfinished);
        var items = string.Join(", ", unfinished.SelectMany(x => x.Steps));
        var backup = unfinished.Select(x => x.Backup).FirstOrDefault(x => x is not null && UpgradeBackup.CanOpen(x));
        var answer = loadParameters.RetryUnfinishedUpgrades ? UnfinishedUpgradeAnswer.Retry
            : upgradePending ? loadParameters.UnfinishedUpgradeFound?.Invoke(package, steps, backup) ?? UnfinishedUpgradeAnswer.Leave
            : UnfinishedUpgradeAnswer.Leave;
        if (answer == UnfinishedUpgradeAnswer.Revert && backup is null)
        {
            log.Error($"The last upgrade of [{project.Name}] names no backup on this computer to put its files back from: restore them from version control, or finish its items by hand and mark it as finished.");
            answer = UnfinishedUpgradeAnswer.Leave;
        }
        if (answer == UnfinishedUpgradeAnswer.Revert)
        {
            RevertedUnfinishedUpgrade = RevertUpgrades(unfinished.Select(x => x.Backup).OfType<string>(), log);
            ClearCachedProject(projectPath.ToOSPath());
            return unfinishedUpgradeAnswers[package] = false;
        }

        if (answer == UnfinishedUpgradeAnswer.MarkFinished)
        {
            ArmUpgradeBackup(loadParameters, log);
            MarkUpgradesFinished([projectPath.ToOSPath()], log, UpgradeBackup);
            ClearCachedProject(projectPath.ToOSPath());
            return unfinishedUpgradeAnswers[package] = true;
        }

        if (answer == UnfinishedUpgradeAnswer.Retry)
        {
            // The retry backs up in the backup of the upgrade it continues, which its record and its report keep naming. The rest
            // of the load backs up there too, unless the backup of the session already has the files of another upgrade.
            var sessionBackup = UpgradeBackup;
            var kept = OpenKeptBackup(unfinished, log);
            var retryOnly = kept is not null && kept != sessionBackup && sessionBackup?.HasChanges(_ => true) == true;
            UpgradeBackup = kept ?? UpgradeBackup;
            ArmUpgradeBackup(loadParameters, log);
            var retry = RetryUnfinished(project, unfinished, log);
            if (retryOnly)
            {
                kept!.RecordState();
                if (UpgradeReport.Projects.FirstOrDefault(x => x.ProjectFullPath == project.FullPath) is { } report)
                    report.BackupFolder = kept.FolderPath;
                UpgradeBackup = sessionBackup;
            }
            ClearCachedProject(projectPath.ToOSPath());
            if (retry.StepsLeft.Count == 0)
                return unfinishedUpgradeAnswers[package] = true;
        }
        else
        {
            log.Info($"The last upgrade of [{project.Name}] is unfinished, with {items} to finish by hand.");
        }

        // Without an upgrade to stop, the project loads as it is: the front-end shows that the upgrade is unfinished
        if (upgradePending)
            log.Error($"The upgrade of [{project.Name}] doesn't run: its last upgrade is unfinished. Run its steps again ('stride upgrade --retry', Retry in Game Studio), or mark it as finished once they are done by hand, then upgrade again.");
        return unfinishedUpgradeAnswers[package] = false;
    }

    /// <summary>
    /// Runs again the project steps that the unfinished upgrades of <paramref name="projects"/> left (see
    /// <see cref="PackageUpgrader.RetrySteps"/>), records the steps still left, and publishes the report of the retry: in the
    /// log, and in the <see cref="UpgradeReportWriter.FileName"/> of the projects when steps are still left.
    /// </summary>
    /// <param name="projects">Projects of the session.</param>
    /// <param name="log">The log.</param>
    /// <returns>What the retry did to each project, in their order; nothing for a project without an unfinished upgrade.</returns>
    public IReadOnlyList<UnfinishedUpgradeRetry> RetryUnfinishedUpgrades(IReadOnlyList<SolutionProject> projects, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(log);

        // Only for the retry: the later saves of the session are not part of the upgrade, and wait for it to end
        using var retryScope = retryLock.EnterScope();
        var sessionBackup = UpgradeBackup;
        try
        {
            var unfinished = projects.Select(project => project.FullPath is not null && File.Exists(project.FullPath.ToOSPath())
                ? VSProjectHelper.GetUnfinishedUpgrades(project.FullPath.ToOSPath())
                : null).ToList();
            var retries = new UnfinishedUpgradeRetry[projects.Count];
            // The projects of one upgrade back up in its backup, which their report names; the projects of another upgrade in its own
            foreach (var upgrade in Enumerable.Range(0, projects.Count).GroupBy(i => unfinished[i]?.Select(x => x.Backup).OfType<string>().FirstOrDefault(), StringComparer.OrdinalIgnoreCase))
            {
                UpgradeBackup = sessionBackup;
                foreach (var i in upgrade)
                {
                    if (unfinished[i] is not { } projectUnfinished)
                    {
                        retries[i] = new UnfinishedUpgradeRetry([], false);
                        continue;
                    }
                    UpgradeBackup = OpenKeptBackup(projectUnfinished, log) ?? UpgradeBackup;
                    retries[i] = RetryUnfinished(projects[i], projectUnfinished, log);
                }
                PublishUpgradeReports(log, null);
            }
            return retries;
        }
        finally
        {
            UpgradeBackup = sessionBackup;
        }
    }

    /// <summary>
    /// Puts back as they were before the last upgrade every file that it and its retries changed, in every project of the
    /// solution, from the backup folders its records name (see <see cref="PackageUpgrader.BackupMetadata"/>): the project files
    /// then record their versions before the upgrade, which a load of the session upgrades again. Each backup first keeps the
    /// files as they are now (see <see cref="UpgradeBackup.KeepCurrentFiles"/>), so that nothing is lost. The
    /// <see cref="UpgradeReportWriter.FileName"/> of the projects whose files a backup holds gets the revert, when the file is
    /// there or files are left to put back by hand.
    /// </summary>
    /// <param name="backupFolders">The backup folders, as <see cref="VSProjectHelper.GetUpgradeRecords"/> reads them.</param>
    /// <param name="log">The log.</param>
    /// <returns>What the revert did.</returns>
    public static UpgradeRevert RevertUpgrades(IEnumerable<string> backupFolders, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(backupFolders);
        ArgumentNullException.ThrowIfNull(log);
        var time = DateTime.Now;
        var folders = backupFolders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var notBack = new List<string>();
        var kept = new List<string>();
        var changed = new List<string>();
        // The revert of each project whose file a backup holds, for its report
        var projects = new Dictionary<string, ProjectRevert>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            if (UpgradeBackup.Open(folder, log) is not { } backup)
            {
                log.Error($"The backup [{folder}] lists no files: the files of the upgrade can't be put back from it.");
                notBack.Add(folder);
                continue;
            }

            var projectReverts = new List<(string Directory, ProjectRevert Revert)>();
            foreach (var projectPath in backup.GetFiles().Where(x => x.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
            {
                if (!projects.TryGetValue(projectPath, out var entry))
                    projects[projectPath] = entry = new ProjectRevert(ReadRecordVersions(projectPath));
                entry.Folders.Add(folder);
                projectReverts.Add((Path.GetDirectoryName(projectPath)! + Path.DirectorySeparatorChar, entry));
            }
            var changedSinceUpgrade = backup.GetChangedFiles();
            string? keptIn;
            try
            {
                keptIn = backup.KeepCurrentFiles();
                if (keptIn is not null)
                {
                    kept.Add(keptIn);
                    projectReverts.ForEach(x => x.Revert.Kept.Add(keptIn));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Error($"The files as they are now could not be kept in [{folder}]: none is put back from it.", e);
                notBack.Add(folder);
                projectReverts.ForEach(x => x.Revert.NotBack.Add(folder));
                continue;
            }
            var failed = backup.Restore(_ => true);
            notBack.AddRange(failed);
            projectReverts.ForEach(x => x.Revert.NotBack.AddRange(failed));

            // A change of the user that the revert replaced: in the report of its project, or of every project outside them
            foreach (var file in changedSinceUpgrade.Except(failed, StringComparer.OrdinalIgnoreCase))
            {
                log.Warning($"[{file}] changed since the upgrade: these changes are now only in [{keptIn}].");
                changed.Add(file);
                var owners = projectReverts.Where(x => file.StartsWith(x.Directory, StringComparison.OrdinalIgnoreCase)).ToList();
                (owners.Count > 0 ? owners : projectReverts).ForEach(x => x.Revert.Changed.Add(file));
            }
        }

        var names = string.Join(", ", folders.Select(x => $"[{x}]"));
        if (notBack.Count == 0)
            log.Info($"Every file the last upgrade changed is put back as it was, from {names}: open the projects again to upgrade them.");
        else
            log.Error($"{notBack.Count} of the files the last upgrade changed could not be put back as they were: copy them from {names}, then open the projects again.");
        if (kept.Count > 0)
            log.Info($"The files as they were before the revert are kept in {string.Join(", ", kept.Select(x => $"[{x}]"))}.");

        foreach (var group in projects.GroupBy(x => UpgradeReportWriter.FindOwner(x.Key), StringComparer.OrdinalIgnoreCase))
        {
            var reportPath = UpgradeReportWriter.GetPath(group.Key);
            try
            {
                var existingText = File.Exists(reportPath) ? File.ReadAllText(reportPath) : null;
                if (existingText is null && group.All(x => x.Value.NotBack.Count == 0 && x.Value.Changed.Count == 0))
                    continue;
                var versions = group.SelectMany(x =>
                {
                    var after = ReadRecordVersions(x.Key);
                    return x.Value.VersionsBefore
                        .Where(y => after.GetValueOrDefault(y.Key) != y.Value)
                        .Select(y => new RevertedVersion(y.Key, y.Value, after.GetValueOrDefault(y.Key)));
                }).ToList();
                var revert = new UpgradeRevert(Merge(x => x.Folders), Merge(x => x.NotBack), Merge(x => x.Kept), Merge(x => x.Changed));
                File.WriteAllText(reportPath, UpgradeReportWriter.AddRevert(existingText, group.Key, [.. group.Select(x => Path.GetFileNameWithoutExtension(x.Key))], revert, versions, time));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Error($"Could not write the upgrade report [{reportPath}]", ex);
            }

            List<string> Merge(Func<ProjectRevert, List<string>> paths) => [.. group.SelectMany(x => paths(x.Value)).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        return new UpgradeRevert(folders, notBack, kept, changed);

        // The versions are for the report only: none for a project MSBuild can't evaluate
        static IReadOnlyDictionary<string, string> ReadRecordVersions(string projectPath)
        {
            try
            {
                return File.Exists(projectPath) ? VSProjectHelper.GetUpgradeRecordVersions(projectPath) : new Dictionary<string, string>();
            }
            catch (Exception e) when (e is Microsoft.Build.Exceptions.InvalidProjectFileException or IOException or UnauthorizedAccessException)
            {
                return new Dictionary<string, string>();
            }
        }
    }

    // What the revert of the last upgrade did to a project whose file a backup holds, for its report
    private sealed record ProjectRevert(IReadOnlyDictionary<string, string> VersionsBefore)
    {
        public List<string> Folders { get; } = [];
        public List<string> NotBack { get; } = [];
        public List<string> Kept { get; } = [];
        public List<string> Changed { get; } = [];
    }

    /// <summary>
    /// Marks the unfinished upgrades of these projects as finished, the steps they left being done by hand (see
    /// <see cref="VSProjectHelper.MarkUpgradesFinished"/>), and adds it to the <see cref="UpgradeReportWriter.FileName"/> of
    /// the projects when the file is there.
    /// </summary>
    /// <param name="projectPaths">The project files.</param>
    /// <param name="log">The log, which also gets the projects that could not be marked.</param>
    /// <param name="backup">The upgrade backup, which gets the project files before they are written; <c>null</c> for none.</param>
    /// <returns>The number of projects that had an unfinished upgrade.</returns>
    public static int MarkUpgradesFinished(IEnumerable<string> projectPaths, ILogger log, UpgradeBackup? backup = null)
    {
        ArgumentNullException.ThrowIfNull(projectPaths);
        ArgumentNullException.ThrowIfNull(log);
        var marked = new List<(string ProjectPath, IReadOnlyList<string> Steps)>();
        foreach (var projectPath in projectPaths.Select(Path.GetFullPath))
        {
            var name = Path.GetFileNameWithoutExtension(projectPath);
            try
            {
                var steps = VSProjectHelper.MarkUpgradesFinished(projectPath, backup).SelectMany(x => x.Steps).ToList();
                if (steps.Count == 0)
                    continue;
                log.Info($"The last upgrade of [{name}] is marked as finished: it had left {string.Join(", ", steps)} to finish by hand.");
                marked.Add((projectPath, steps));
            }
            catch (Exception e) when (e is Microsoft.Build.Exceptions.InvalidProjectFileException or IOException or UnauthorizedAccessException)
            {
                log.Error($"Could not mark the upgrade of [{name}] as finished: {e.Message}", e);
            }
        }

        var time = DateTime.Now;
        foreach (var group in marked.GroupBy(x => UpgradeReportWriter.FindOwner(x.ProjectPath), StringComparer.OrdinalIgnoreCase))
        {
            var reportPath = UpgradeReportWriter.GetPath(group.Key);
            try
            {
                if (File.Exists(reportPath))
                    File.WriteAllText(reportPath, UpgradeReportWriter.AddMarkedFinished(File.ReadAllText(reportPath), group.Key, [.. group.Select(x => (Path.GetFileNameWithoutExtension(x.ProjectPath), x.Steps))], time));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Error($"Could not write the upgrade report [{reportPath}]", ex);
            }
        }
        return marked.Count;
    }

    // The backup of the unfinished upgrade a retry continues, which gets the files the retry changes so that a revert puts them
    // back as they were before that upgrade: the backup of the session when it is that one; null when none can be opened
    private UpgradeBackup? OpenKeptBackup(IReadOnlyList<UnfinishedUpgrade> unfinished, ILogger log)
    {
        var folders = unfinished.Select(x => x.Backup).OfType<string>().ToList();
        if (UpgradeBackup is { } current && folders.Contains(current.FolderPath, StringComparer.OrdinalIgnoreCase))
            return current;
        return folders.Select(x => UpgradeBackup.Open(x, log)).FirstOrDefault(x => x is not null);
    }

    // Runs again the project steps of each unfinished upgrade, and records the steps each still leaves, with the backup of the
    // upgrade while the retry backs up in it
    private UnfinishedUpgradeRetry RetryUnfinished(SolutionProject project, IReadOnlyList<UnfinishedUpgrade> unfinished, ILogger log)
    {
        var projectPath = project.FullPath;
        var left = new List<UpgradeStepInfo>();
        var changedProject = false;
        foreach (var record in unfinished)
        {
            var upgrader = AssetRegistry.GetPackageUpgraderByName(record.Upgrader);
            if (upgrader is null || !PackageVersion.TryParse(record.Version, out var version))
            {
                left.AddRange(DescribeSteps(upgrader, record.Steps));
                continue;
            }

            var report = UpgradeReport.AddRetry(projectPath, upgrader, version, record.Steps);
            upgrader.RetrySteps(this, project, report, log);
            changedProject |= report.Steps.Any(x => x.ChangedFiles.Count > 0);
            var recordLeft = report.Steps.Where(x => x.IsLeftover).Select(x => x.Id ?? x.Title).ToList();
            left.AddRange(DescribeSteps(upgrader, recordLeft));
            try
            {
                var backupFolder = record.Backup is not null && string.Equals(record.Backup, UpgradeBackup?.FolderPath, StringComparison.OrdinalIgnoreCase) ? record.Backup : null;
                VSProjectHelper.SetUpgradeRecord(projectPath.ToOSPath(), record.Upgrader, record.Version, UpgradeBackup, recordLeft, backupFolder);
            }
            catch (Exception ex)
            {
                log.Error($"Could not record in [{projectPath.GetFileName()}] the steps the [{record.Upgrader}] upgrade still leaves", ex);
            }
        }

        if (left.Count == 0)
            log.Info($"The steps the last upgrade of [{project.Name}] left are done: the upgrade is finished.");
        else
            log.Warning($"The last upgrade of [{project.Name}] still leaves {string.Join(", ", left.Select(x => x.Id.Length > 0 ? x.Id : x.Title))} to finish by hand: mark it as finished once they are done.");
        return new UnfinishedUpgradeRetry(left, changedProject);
    }

    /// <summary>
    /// The steps that unfinished upgrades left, as their upgraders declare them, with whether a retry runs them (see
    /// <see cref="UpgradeStepInfo.CanRetry"/>).
    /// </summary>
    /// <param name="unfinished">The unfinished upgrades, as <see cref="VSProjectHelper.GetUnfinishedUpgrades"/> reads them.</param>
    /// <returns>
    /// The steps; a step its upgrader no longer declares, or whose upgrader isn't loaded, has only its ID, and a part of the
    /// upgrade that is not a step has only its title.
    /// </returns>
    public static IReadOnlyList<UpgradeStepInfo> DescribeUnfinishedSteps(IEnumerable<UnfinishedUpgrade> unfinished)
    {
        ArgumentNullException.ThrowIfNull(unfinished);
        return unfinished.SelectMany(x => DescribeSteps(AssetRegistry.GetPackageUpgraderByName(x.Upgrader), x.Steps)).ToList();
    }

    // The steps of the upgrader with these IDs, as it declares them, and whether a retry runs them; a step it no longer
    // declares, or an upgrader that isn't loaded, gives only its ID, and a part of the upgrade that isn't a step only its title
    private static IEnumerable<UpgradeStepInfo> DescribeSteps(PackageUpgrader? upgrader, IEnumerable<string> ids)
    {
        var steps = upgrader?.GetUpgradeSteps(new PackageVersion("0.0.0")).ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase) ?? [];
        return ids.Select(id => (steps.GetValueOrDefault(id) ?? (UpgradeStepInfo.IsStepId(id) ? new UpgradeStepInfo(id, "", null) : new UpgradeStepInfo("", id, null)))
            with { CanRetry = UpgradeStepInfo.IsStepId(id) && upgrader?.CanRetryStep(id) == true });
    }

    // Records in the project the versions its completed upgrades moved it to (see PackageUpgrader.UpgradeRecordItem), with the
    // backup that reverts them when they left items to do by hand
    private void SaveUpgradedVersions(SolutionProject project, ILogger log)
    {
        var backupFolder = UpgradeReport.Projects.FirstOrDefault(x => x.ProjectFullPath == project.FullPath)?.HasLeftovers == true ? UpgradeBackup?.FolderPath : null;
        foreach (var (upgrader, version) in project.UpgradedVersions.ToList())
        {
            try
            {
                VSProjectHelper.SetUpgradeRecord(project.FullPath.ToOSPath(), upgrader, version, UpgradeBackup, backupFolder: backupFolder);
                project.UpgradedVersions.Remove(upgrader);
            }
            catch (Exception ex)
            {
                log.Error($"Could not record in [{project.FullPath.GetFileName()}] that the [{upgrader}] upgrade moved it to version [{version}]", ex);
            }
        }
    }
}
