// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.Versioning;

namespace Stride.VisualStudio.Commands;

/// <summary>
/// What the last Stride upgrade of a solution left, read from the upgrade records of its projects, as the upgrade banner
/// of Game Studio reads it: steps left unfinished, a backup to revert from, references raised by hand, the report.
/// </summary>
/// <param name="References">The Stride version the projects reference.</param>
/// <param name="RecordedVersion">The oldest version the Stride upgrade records, when it is below <paramref name="References"/>: the references were raised by hand, and the steps between didn't run.</param>
/// <param name="UnfinishedSteps">The steps the last upgrades left to finish by hand.</param>
/// <param name="CanRetry">Whether some of these steps run again on a retry.</param>
/// <param name="CanRevert">Whether a backup the records name is there to revert from.</param>
/// <param name="Report">The upgrade report next to the solution, when there is one.</param>
internal sealed record SolutionUpgradeState(
    NuGetVersion References, NuGetVersion? RecordedVersion, IReadOnlyList<string> UnfinishedSteps, bool CanRetry, bool CanRevert, string? Report)
{
    // UpgradeReportWriter.FileName of Stride.Core.Assets: next to the solution the upgrade ran on.
    public const string ReportFileName = "upgrade-report.md";

    // UpgradeBackup.FolderNamePrefix of Stride.Core.Assets: the backup folders, next to the solution.
    private const string BackupFolderPrefix = ".stride-backup-";

    /// <summary>
    /// The report an upgrade of the solution in <paramref name="solutionDirectory"/> wrote since <paramref name="since"/> (Stride
    /// 4.5+), or <c>null</c>: next to the solution when it left items to do by hand, in its backup folder when it put the files
    /// back after a failure.
    /// </summary>
    public static string? FindReportWrittenSince(string solutionDirectory, DateTime since)
        => Directory.EnumerateDirectories(solutionDirectory, BackupFolderPrefix + "*")
            .Select(folder => Path.Combine(folder, ReportFileName))
            .Prepend(Path.Combine(solutionDirectory, ReportFileName))
            .Where(report => File.Exists(report) && File.GetLastWriteTimeUtc(report) >= since)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

    /// <summary>Whether something is left for the user to act on.</summary>
    public bool IsPending => RecordedVersion is not null || UnfinishedSteps.Count > 0 || CanRevert || Report is not null;

    /// <summary>
    /// Reads the state of <paramref name="solutionPath"/>, whose projects reference Stride <paramref name="references"/>.
    /// </summary>
    public static async Task<SolutionUpgradeState> ReadAsync(string solutionPath, NuGetVersion references, CancellationToken cancellationToken)
    {
        var projects = await StrideVersionResolver.EnumerateProjectsAsync(solutionPath, cancellationToken);
        var records = projects.SelectMany(project => UpgradeRecord.Read(project).Select(record => (Project: project, Record: record))).ToList();

        var recorded = records
            .Where(x => string.Equals(x.Record.Upgrader, UpgradeRecord.StrideUpgrader, StringComparison.OrdinalIgnoreCase))
            .Select(x => NuGetVersion.TryParse(x.Record.Version, out var version) ? version : null)
            .OfType<NuGetVersion>()
            .Min();
        var unfinished = records.SelectMany(x => x.Record.Unfinished).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var canRevert = records.Any(x => x.Record.Backup is { } backup && Directory.Exists(Path.Combine(Path.GetDirectoryName(x.Project)!, backup)));
        var report = Path.Combine(Path.GetDirectoryName(solutionPath)!, ReportFileName);

        return new SolutionUpgradeState(
            references,
            recorded is not null && recorded.Version < references.Version ? recorded : null,
            unfinished,
            unfinished.Any(UpgradeRecord.IsRetryable),
            canRevert,
            File.Exists(report) ? report : null);
    }
}
