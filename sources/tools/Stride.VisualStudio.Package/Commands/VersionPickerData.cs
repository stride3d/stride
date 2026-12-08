// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.Serialization;
using Microsoft.VisualStudio.Extensibility.UI;
using NuGet.Versioning;

namespace Stride.VisualStudio.Commands;

/// <summary>One upgrade-log line and its severity ("Info", "Warning" or "Error"), used to colour it.</summary>
[DataContract]
internal sealed class LogLine
{
    public LogLine(string text, string severity)
    {
        Text = text;
        Severity = severity;
    }

    [DataMember]
    public string Text { get; }

    [DataMember]
    public string Severity { get; }

    /// <summary>Classifies a line by its leading word or an MSBuild-style ": warning"/": error".</summary>
    public static LogLine Classify(string text)
    {
        var firstWord = new string(text.TrimStart().TakeWhile(char.IsLetter).ToArray());
        if (firstWord.Equals("error", StringComparison.OrdinalIgnoreCase) || text.Contains(": error", StringComparison.OrdinalIgnoreCase))
            return new LogLine(text, "Error");
        if (firstWord.Equals("warning", StringComparison.OrdinalIgnoreCase) || text.Contains(": warning", StringComparison.OrdinalIgnoreCase))
            return new LogLine(text, "Warning");
        return new LogLine(text, "Info");
    }
}

/// <summary>A major.minor line (e.g. "4.4") and its versions, newest first.</summary>
[DataContract]
internal sealed class VersionLine
{
    public VersionLine(string line, IReadOnlyList<string> versions)
    {
        Line = line;
        Versions = versions;
    }

    [DataMember]
    public string Line { get; }

    [DataMember]
    public IReadOnlyList<string> Versions { get; }
}

/// <summary>One thing the last upgrade left: a title, and what it means.</summary>
[DataContract]
internal sealed class PendingItem
{
    public PendingItem(string title, string text)
    {
        Title = title;
        Text = text;
    }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string Text { get; }
}

/// <summary>An action of the Update Stride dialog, which <see cref="VersionPickerData"/> asks the command to run.</summary>
internal enum UpgradeAction
{
    /// <summary>Upgrades to the version picked, from the version <see cref="VersionPickerData.StartFromReferences"/> chooses.</summary>
    Update,

    /// <summary>Runs again the steps the last upgrade left unfinished.</summary>
    Retry,

    /// <summary>Marks the last upgrade as finished, once its steps left are done by hand.</summary>
    MarkFinished,

    /// <summary>Puts back every file the last upgrade changed, from its backup.</summary>
    Revert,

    /// <summary>Opens the upgrade report in the editor.</summary>
    OpenReport,
}

/// <summary>
/// Data context for <see cref="VersionPickerControl"/>. Runs the whole flow in one dialog: what the last upgrade left
/// (references raised by hand, unfinished steps, a backup, a report) with the actions that apply, a loading state while
/// versions are fetched, a major.minor line + version picker with toggles for pre-releases, nightly builds and local builds,
/// and the log of the action that runs.
/// </summary>
[DataContract]
internal sealed class VersionPickerData : NotifyPropertyChangedObject
{
    private IReadOnlyList<NuGetVersion>? offered;
    private IReadOnlyList<VersionLine> lines = [];
    private string references = string.Empty;
    private SolutionUpgradeState? state;
    private string prompt = string.Empty;
    private string selectedLine = string.Empty;
    private string selectedVersion = string.Empty;
    private bool includePrerelease;
    private bool includeNightly;
    private bool includeLocalBuilds;
    private bool isLoading = true;
    private bool hasVersions;
    private bool hasPrerelease;
    private bool hasNightly;
    private bool hasLocalBuilds;
    private bool isUpdating;
    private bool isBusy = true;
    private bool startFromReferences;
    private string statusMessage = string.Empty;
    private string resultMessage = string.Empty;
    private string startFromRecordLabel = string.Empty;
    private string startFromReferencesLabel = string.Empty;
    private string updateLabel = "Update";
    private string updateNote = string.Empty;
    private bool hasPending;
    private bool showStartFrom;
    private bool showRetry;
    private bool showMarkFinished;
    private bool showRevert;
    private bool showOpenReport;
    private string? report;
    private Func<UpgradeAction, string, Func<string, Task>, CancellationToken, Task<bool?>>? runAction;

    public VersionPickerData()
    {
        UpdateCommand = Command(UpgradeAction.Update);
        RetryCommand = Command(UpgradeAction.Retry);
        MarkFinishedCommand = Command(UpgradeAction.MarkFinished);
        RevertCommand = Command(UpgradeAction.Revert);
        OpenReportCommand = Command(UpgradeAction.OpenReport);

        AsyncCommand Command(UpgradeAction action) => new((_, cancellationToken) => RunAsync(action, cancellationToken)) { CanExecute = false };
    }

    /// <summary>The line above the version picker, which names the version the references are on.</summary>
    [DataMember]
    public string Prompt
    {
        get => prompt;
        private set => SetProperty(ref prompt, value);
    }

    [DataMember]
    public ObservableList<string> Lines { get; } = new();

    [DataMember]
    public ObservableList<string> Versions { get; } = new();

    /// <summary>The log of the action that runs, one entry per line, streamed while it runs.</summary>
    [DataMember]
    public ObservableList<LogLine> LogLines { get; } = new();

    /// <summary>What the last upgrade left, one item each.</summary>
    [DataMember]
    public ObservableList<PendingItem> PendingItems { get; } = new();

    /// <summary>Upgrades to the selected version; enabled once a version is picked and no upgrade is left unfinished.</summary>
    [DataMember]
    public AsyncCommand UpdateCommand { get; }

    /// <summary>Runs again the steps the last upgrade left unfinished.</summary>
    [DataMember]
    public AsyncCommand RetryCommand { get; }

    /// <summary>Marks the last upgrade as finished.</summary>
    [DataMember]
    public AsyncCommand MarkFinishedCommand { get; }

    /// <summary>Puts back the files the last upgrade changed.</summary>
    [DataMember]
    public AsyncCommand RevertCommand { get; }

    /// <summary>Opens the upgrade report in the editor.</summary>
    [DataMember]
    public AsyncCommand OpenReportCommand { get; }

    /// <summary>Whether the last upgrade left something (drives the section being shown).</summary>
    [DataMember]
    public bool HasPending
    {
        get => hasPending;
        private set => SetProperty(ref hasPending, value);
    }

    /// <summary>
    /// Whether the upgrade starts from the version of the references raised by hand, counting the steps up to it as done by
    /// hand, rather than from the version of the upgrade record.
    /// </summary>
    [DataMember]
    public bool StartFromReferences
    {
        get => startFromReferences;
        set
        {
            if (SetProperty(ref startFromReferences, value))
            {
                RaiseNotifyPropertyChangedEvent(nameof(StartFromRecord));
                RefreshUpdate();
            }
        }
    }

    /// <summary>The opposite of <see cref="StartFromReferences"/>, for its radio button.</summary>
    [DataMember]
    public bool StartFromRecord
    {
        get => !startFromReferences;
        set => StartFromReferences = !value;
    }

    /// <summary>The label of <see cref="StartFromRecord"/>, which names the version of the upgrade record.</summary>
    [DataMember]
    public string StartFromRecordLabel
    {
        get => startFromRecordLabel;
        private set => SetProperty(ref startFromRecordLabel, value);
    }

    /// <summary>The label of <see cref="StartFromReferences"/>, which names the version of the references.</summary>
    [DataMember]
    public string StartFromReferencesLabel
    {
        get => startFromReferencesLabel;
        private set => SetProperty(ref startFromReferencesLabel, value);
    }

    /// <summary>Whether the references were raised by hand (drives the choice of where to start being shown).</summary>
    [DataMember]
    public bool ShowStartFrom
    {
        get => showStartFrom;
        private set => SetProperty(ref showStartFrom, value);
    }

    /// <summary>The label of the update button: "Set the record" when the update runs no step.</summary>
    [DataMember]
    public string UpdateLabel
    {
        get => updateLabel;
        private set => SetProperty(ref updateLabel, value);
    }

    /// <summary>What the update does when it isn't plain, or empty.</summary>
    [DataMember]
    public string UpdateNote
    {
        get => updateNote;
        private set => SetProperty(ref updateNote, value);
    }

    /// <summary>Whether some unfinished steps run again (drives <see cref="RetryCommand"/> being shown).</summary>
    [DataMember]
    public bool ShowRetry
    {
        get => showRetry;
        private set => SetProperty(ref showRetry, value);
    }

    /// <summary>Whether the last upgrade is unfinished (drives <see cref="MarkFinishedCommand"/> being shown).</summary>
    [DataMember]
    public bool ShowMarkFinished
    {
        get => showMarkFinished;
        private set => SetProperty(ref showMarkFinished, value);
    }

    /// <summary>Whether a backup is there to revert from (drives <see cref="RevertCommand"/> being shown).</summary>
    [DataMember]
    public bool ShowRevert
    {
        get => showRevert;
        private set => SetProperty(ref showRevert, value);
    }

    /// <summary>Whether there is an upgrade report (drives <see cref="OpenReportCommand"/> being shown).</summary>
    [DataMember]
    public bool ShowOpenReport
    {
        get => showOpenReport;
        private set => SetProperty(ref showOpenReport, value);
    }

    /// <summary>True while versions are being fetched.</summary>
    [DataMember]
    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
                IsBusy = isLoading || isUpdating;
        }
    }

    /// <summary>True while an action runs.</summary>
    [DataMember]
    public bool IsUpdating
    {
        get => isUpdating;
        private set
        {
            if (SetProperty(ref isUpdating, value))
                IsBusy = isLoading || isUpdating;
        }
    }

    /// <summary>True while versions are fetched or an action runs (drives the progress bar).</summary>
    [DataMember]
    public bool IsBusy
    {
        get => isBusy;
        private set => SetProperty(ref isBusy, value);
    }

    /// <summary>True once versions are available to pick (drives the combo boxes being enabled).</summary>
    [DataMember]
    public bool HasVersions
    {
        get => hasVersions;
        private set => SetProperty(ref hasVersions, value);
    }

    /// <summary>Whether any pre-release versions exist to toggle (drives the checkbox being enabled).</summary>
    [DataMember]
    public bool HasPrerelease
    {
        get => hasPrerelease;
        private set => SetProperty(ref hasPrerelease, value);
    }

    /// <summary>Whether any nightly builds exist to toggle (drives the checkbox being shown).</summary>
    [DataMember]
    public bool HasNightly
    {
        get => hasNightly;
        private set => SetProperty(ref hasNightly, value);
    }

    /// <summary>Whether any local builds of a Stride checkout exist to toggle (drives the checkbox being shown).</summary>
    [DataMember]
    public bool HasLocalBuilds
    {
        get => hasLocalBuilds;
        private set => SetProperty(ref hasLocalBuilds, value);
    }

    /// <summary>Set when the fetch failed or offers no version to upgrade to; shown in place of the versions.</summary>
    [DataMember]
    public string StatusMessage
    {
        get => statusMessage;
        private set => SetProperty(ref statusMessage, value);
    }

    /// <summary>Set when an action finishes, with the success or failure summary.</summary>
    [DataMember]
    public string ResultMessage
    {
        get => resultMessage;
        private set => SetProperty(ref resultMessage, value);
    }

    [DataMember]
    public bool IncludePrerelease
    {
        get => includePrerelease;
        set
        {
            if (SetProperty(ref includePrerelease, value))
                RefreshLines();
        }
    }

    [DataMember]
    public bool IncludeNightly
    {
        get => includeNightly;
        set
        {
            if (SetProperty(ref includeNightly, value))
                RefreshLines();
        }
    }

    [DataMember]
    public bool IncludeLocalBuilds
    {
        get => includeLocalBuilds;
        set
        {
            if (SetProperty(ref includeLocalBuilds, value))
                RefreshLines();
        }
    }

    // Set by the combo boxes. While their items are replaced, they clear their selection and send that back, which may come after
    // the extension selected one of the new items: a value not in the list is answered with the extension's own selection.
    [DataMember]
    public string SelectedLine
    {
        get => selectedLine;
        set
        {
            if (value is null || !Lines.Contains(value))
                RaiseNotifyPropertyChangedEvent(nameof(SelectedLine));
            else
                SelectLine(value);
        }
    }

    [DataMember]
    public string SelectedVersion
    {
        get => selectedVersion;
        set
        {
            if (value is null || !Versions.Contains(value))
                RaiseNotifyPropertyChangedEvent(nameof(SelectedVersion));
            else
                SelectVersion(value);
        }
    }

    private void SelectLine(string line)
    {
        if (SetProperty(ref selectedLine, line, nameof(SelectedLine)))
            RefreshVersions();
    }

    private void SelectVersion(string version)
    {
        if (SetProperty(ref selectedVersion, version, nameof(SelectedVersion)))
            RefreshUpdate();
    }

    /// <summary>
    /// Supplies the delegate that runs an action, given the selected version and a log-line sink: <c>true</c> or
    /// <c>false</c> once it ran, <c>null</c> when nothing ran (cancelled, or an action without a log).
    /// </summary>
    public void SetActionRunner(Func<UpgradeAction, string, Func<string, Task>, CancellationToken, Task<bool?>> runner) => runAction = runner;

    /// <summary>Names the report the action wrote in the result message.</summary>
    public void SetReport(string fileName) => report = fileName;

    /// <summary>Shows what the last upgrade of the solution left, and the actions that apply.</summary>
    public void SetState(SolutionUpgradeState upgradeState)
    {
        state = upgradeState;
        var references = upgradeState.References.ToNormalizedString();
        var recorded = upgradeState.RecordedVersion?.ToNormalizedString();
        Prompt = $"Update Stride packages from {references} to:";

        PendingItems.Clear();
        if (recorded is not null)
            PendingItems.Add(new PendingItem(
                "The Stride references were raised by hand",
                $"They are on {references}, but the upgrade record says {recorded}: the upgrade steps between them didn't run.{Environment.NewLine}"
                + $"Pick {references} below to run them, or a newer version to run them and go further.{Environment.NewLine}"
                + $"To go below {references}, put the Stride package references back by hand first."));
        if (upgradeState.UnfinishedSteps.Count > 0)
            PendingItems.Add(new PendingItem(
                "The last upgrade is unfinished",
                (upgradeState.CanRetry
                    ? $"{upgradeState.UnfinishedSteps.Count} step(s) left: retry them, or do them by hand and mark the upgrade as finished."
                    : $"{upgradeState.UnfinishedSteps.Count} step(s) left that don't run again: do them by hand, then mark the upgrade as finished.")
                + $"{Environment.NewLine}Nothing upgrades further before that."));
        if (upgradeState.CanRevert)
            PendingItems.Add(new PendingItem("A backup of the last upgrade is kept", "Revert puts back the files it changed as they were before it."));
        if (upgradeState.Report is not null)
            PendingItems.Add(new PendingItem("Items to check by hand", $"The last upgrade listed them in {SolutionUpgradeState.ReportFileName}."));
        HasPending = upgradeState.IsPending;
        ShowRetry = upgradeState.CanRetry;
        ShowMarkFinished = upgradeState.UnfinishedSteps.Count > 0;
        ShowRevert = upgradeState.CanRevert;
        ShowOpenReport = upgradeState.Report is not null;

        ShowStartFrom = recorded is not null;
        StartFromRecordLabel = recorded is not null ? $"{recorded}, the version of the upgrade record (recommended): runs the steps that were skipped" : string.Empty;
        StartFromReferencesLabel = recorded is not null ? $"{references}, the version of the package references: counts the steps up to it as done by hand" : string.Empty;
        if (recorded is null)
            StartFromReferences = false;
        RefreshUpdate();
    }

    /// <summary>
    /// Fills the picker with the versions to upgrade to from <paramref name="currentReferences"/>, and selects
    /// <paramref name="preferred"/> when it is one of them, else the newest.
    /// </summary>
    public void SetVersions(IReadOnlyList<NuGetVersion> versions, NuGetVersion? preferred, NuGetVersion currentReferences)
    {
        offered = versions;
        references = currentReferences.ToNormalizedString();
        HasPrerelease = versions.Any(version => UpgradeTargets.KindOf(version) == VersionKind.Prerelease);
        HasNightly = versions.Any(version => UpgradeTargets.KindOf(version) == VersionKind.Nightly);
        HasLocalBuilds = versions.Any(version => UpgradeTargets.KindOf(version) == VersionKind.LocalBuild);

        // The preferred version (the references' own, after a hand bump) is shown whatever its kind. Otherwise pre-releases are
        // shown when there's no release, as the launcher offers a line with only betas; nightly and local builds only on request.
        var preferredKind = preferred is not null && versions.Contains(preferred) ? UpgradeTargets.KindOf(preferred) : (VersionKind?)null;
        var hasRelease = versions.Any(version => UpgradeTargets.KindOf(version) == VersionKind.Release);
        SetProperty(ref includePrerelease, preferredKind == VersionKind.Prerelease || (preferredKind is null && !hasRelease && hasPrerelease), nameof(IncludePrerelease));
        SetProperty(ref includeNightly, preferredKind == VersionKind.Nightly, nameof(IncludeNightly));
        SetProperty(ref includeLocalBuilds, preferredKind == VersionKind.LocalBuild, nameof(IncludeLocalBuilds));
        RefreshLines();
        if (preferredKind is not null)
        {
            var version = preferred!.ToNormalizedString();
            SelectLine(lines.First(line => line.Versions.Contains(version)).Line);
            SelectVersion(version);
        }
        IsLoading = false;
        RefreshUpdate();
    }

    /// <summary>Leaves the loading state with a message instead of a version list (an error).</summary>
    public void Fail(string message)
    {
        StatusMessage = message;
        IsLoading = false;
        RefreshUpdate();
    }

    private async Task RunAsync(UpgradeAction action, CancellationToken cancellationToken)
    {
        if (runAction is null || isUpdating)
            return;

        IsUpdating = true;
        RefreshUpdate();
        report = null;
        ResultMessage = string.Empty;

        bool? succeeded;
        try
        {
            succeeded = await runAction(action, selectedVersion, line => { LogLines.Add(LogLine.Classify(line)); return Task.CompletedTask; }, cancellationToken);
        }
        catch (Exception exception)
        {
            LogLines.Add(LogLine.Classify(exception.Message));
            succeeded = false;
        }

        IsUpdating = false;
        if (succeeded is { } done)
        {
            ResultMessage = (done, report) switch
            {
                (true, null) => "Done.",
                (true, _) => $"Done, with items left to do by hand: see {report}.",
                (false, null) => "Failed — see the log above.",
                (false, _) => $"Failed — see the log above, and {report}.",
            };
        }
        RefreshUpdate();
    }

    // What the update button does, and which actions are enabled: each when it applies and nothing runs. A solution whose last
    // upgrade is unfinished upgrades no further until it is finished.
    private void RefreshUpdate()
    {
        var references = state?.References.ToNormalizedString();
        var recordOnly = state?.RecordedVersion is not null && startFromReferences && selectedVersion == references;
        UpdateLabel = recordOnly ? "Set the record" : "Update";
        UpdateNote = recordOnly ? $"No upgrade step runs: this only sets the upgrade record to {references}." : string.Empty;

        var idle = !isUpdating && !isLoading;
        var unfinished = state?.UnfinishedSteps.Count > 0;
        UpdateCommand.CanExecute = idle && hasVersions && !unfinished && !string.IsNullOrWhiteSpace(selectedVersion);
        RetryCommand.CanExecute = idle && state?.CanRetry == true;
        MarkFinishedCommand.CanExecute = idle && unfinished;
        RevertCommand.CanExecute = idle && state?.CanRevert == true;
        OpenReportCommand.CanExecute = idle && state?.Report is not null;
    }

    private bool IsShown(NuGetVersion version) => UpgradeTargets.KindOf(version) switch
    {
        VersionKind.Prerelease => includePrerelease,
        VersionKind.Nightly => includeNightly,
        VersionKind.LocalBuild => includeLocalBuilds,
        _ => true,
    };

    // Rebuilds the line list for the kinds of versions shown, keeping the selected line when it stays present and otherwise
    // falling back to the newest, then the versions of that line, which change with the kinds shown too. With none, says why.
    // Each list is replaced in one change: the combo box shows it at once.
    private void RefreshLines()
    {
        if (offered is null)
            return;

        lines = BuildLines(offered.Where(IsShown));
        var previous = selectedLine;
        Lines.Clear();
        Lines.AddRange(lines.Select(line => line.Line).ToList());

        SetProperty(ref selectedLine, lines.Any(line => line.Line == previous) ? previous : lines.FirstOrDefault()?.Line ?? string.Empty, nameof(SelectedLine));
        RefreshVersions();
        HasVersions = lines.Count > 0;
        StatusMessage = lines.Count > 0 ? string.Empty
            : offered.Count == 0 ? $"No newer Stride version (4.4+) is available from your package sources (current is {references})."
            : $"Only {HiddenKinds()} are newer than {references}: tick a box below to see them.";
        RefreshUpdate();
    }

    // The kinds of versions offered but not shown, for the message of an empty picker.
    private string HiddenKinds()
    {
        var hidden = new List<string>();
        if (hasPrerelease && !includePrerelease)
            hidden.Add("pre-release versions");
        if (hasNightly && !includeNightly)
            hidden.Add("nightly builds");
        if (hasLocalBuilds && !includeLocalBuilds)
            hidden.Add("local builds");
        return string.Join(" and ", hidden);
    }

    // Groups the versions into major.minor lines (newest line first, newest version first within each).
    private static IReadOnlyList<VersionLine> BuildLines(IEnumerable<NuGetVersion> versions)
        => versions
            .GroupBy(version => (version.Version.Major, version.Version.Minor))
            .OrderByDescending(line => line.Key)
            .Select(line => new VersionLine(
                $"{line.Key.Major}.{line.Key.Minor}",
                line.OrderByDescending(version => version).Select(version => version.ToNormalizedString()).ToList()))
            .ToList();

    // Rebuilds the version list for the selected line, keeping the selected version when it stays present and
    // otherwise falling back to the newest in the line.
    private void RefreshVersions()
    {
        var line = lines.FirstOrDefault(candidate => candidate.Line == selectedLine);
        var previous = selectedVersion;
        Versions.Clear();
        Versions.AddRange(line?.Versions.ToList() ?? []);

        SelectVersion(line is not null && line.Versions.Contains(previous) ? previous : line?.Versions.FirstOrDefault() ?? string.Empty);
    }
}
