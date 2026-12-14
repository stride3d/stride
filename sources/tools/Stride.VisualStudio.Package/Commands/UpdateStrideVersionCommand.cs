// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.Documents;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.ProjectSystem.Query;
using Microsoft.VisualStudio.RpcContracts.Notifications;
using NuGet.Versioning;

// The output window API is still marked experimental in the Extensibility SDK. The project sets NoWarn for this,
// but the shared release build passes a global NoWarn that overrides it, so suppress it at the source too.
#pragma warning disable VSEXTPREVIEW_OUTPUTWINDOW

namespace Stride.VisualStudio.Commands;

/// <summary>
/// Upgrades the solution to a newer Stride version chosen by the user, and ends what its last upgrade left (references
/// raised by hand, unfinished steps, a backup to revert from), delegating to the bundled <c>stride</c> CLI (which installs
/// the target if needed and runs the version-matched asset compiler).
/// </summary>
[VisualStudioContribution]
internal sealed class UpdateStrideVersionCommand : Command
{
    private static string GameStudioOpenMessage(string gameStudio) =>
        $"{gameStudio} has this solution open: close it before you update Stride. When it saves, its assets in memory overwrite the upgraded files.";

    // Same solution-node group as Open in Game Studio; a slightly higher priority sits just below it.
    private static readonly Guid VsMainMenu = new("d309f791-903f-11d0-9efc-00a0c911004f");
    private const int SolutionExploreGroup = 0x0265;

    public override CommandConfiguration CommandConfiguration => new("%Stride.VisualStudio.UpdateStrideVersion.DisplayName%")
    {
        Icon = new(ImageMoniker.Custom("GameStudio"), IconSettings.IconAndText),
        Placements =
        [
            CommandPlacement.KnownPlacements.ExtensionsMenu,
            CommandPlacement.VsctParent(VsMainMenu, id: SolutionExploreGroup, priority: 0x0210),
        ],
        VisibleWhen = ExtensionEntrypoint.StrideSolution,
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        var shell = this.Extensibility.Shell();

        var solutions = await this.Extensibility.Workspaces().QuerySolutionAsync(
            solution => solution.With(s => s.Path),
            cancellationToken);
        var solutionPath = solutions.FirstOrDefault()?.Path;
        if (string.IsNullOrEmpty(solutionPath))
        {
            await shell.ShowPromptAsync("Open a Stride solution first.", PromptOptions.OK, cancellationToken);
            return;
        }

        var workingDirectory = Path.GetDirectoryName(solutionPath)!;

        var current = await StrideVersionResolver.ResolveVersionAsync(solutionPath, cancellationToken);
        if (current is null)
        {
            await shell.ShowPromptAsync("This solution doesn't reference Stride.", PromptOptions.OK, cancellationToken);
            return;
        }

        // Brought to the front only when asked: it would cover this message
        if (RunningGameStudio.Find(solutionPath) is { } gameStudio)
        {
            var choices = new ChoiceResultCollection<bool> { { "Show Game Studio", true }, { "Close", false } };
            if (await shell.ShowPromptAsync(GameStudioOpenMessage(gameStudio.Description), new PromptOptions<bool>(choices, 0, false), cancellationToken))
                RunningGameStudio.BringToFront(gameStudio.Window);
            return;
        }

        // The whole flow lives in one dialog: it shows what the last upgrade left with its actions, fetches the available
        // versions while it shows, then runs the action the user clicks, streaming its log into the dialog. After each action
        // it reads the solution again: what is left, and the versions to offer from its references. The log is also mirrored
        // to the Stride output window for later inspection.
        var channel = await GetOutputChannelAsync(cancellationToken);
        var data = new VersionPickerData();
        var state = await SolutionUpgradeState.ReadAsync(solutionPath, current, cancellationToken);
        data.SetState(state);
        IReadOnlyList<NuGetVersion>? available = null;
        data.SetActionRunner(async (action, version, appendLine, token) =>
        {
            if (action == UpgradeAction.OpenReport)
            {
                if (state.Report is { } report)
                    OpenReport(report, channel);
                return null;
            }

            var ran = await RunActionAsync(data, action, version, solutionPath!, state, channel, appendLine, token);
            if (await StrideVersionResolver.ResolveVersionAsync(solutionPath!, token) is { } references)
            {
                state = await SolutionUpgradeState.ReadAsync(solutionPath!, references, token);
                data.SetState(state);
                if (available is not null)
                    ShowVersions(data, available, state);
            }
            return ran;
        });

        using var control = new VersionPickerControl(data);
        var populateTask = FetchAndShowVersionsAsync();
        await shell.ShowDialogAsync(control, "Update Stride", DialogOption.Close, cancellationToken);
        await populateTask;

        async Task FetchAndShowVersionsAsync()
        {
            available = await FetchVersionsAsync(data, workingDirectory, cancellationToken);
            if (available is not null)
                ShowVersions(data, available, state);
        }
    }

    // A single reused output channel: CreateOutputChannelAsync throws if the same display name is created twice.
    private static OutputChannel? outputChannel;

    private async Task<OutputChannel> GetOutputChannelAsync(CancellationToken cancellationToken)
        => outputChannel ??= await this.Extensibility.Views().Output.CreateOutputChannelAsync("Stride", cancellationToken);

    // Runs the action through 'stride upgrade', forwarding each log line to both the dialog and the Stride output window.
    // 'upgrade' installs the target if missing, then runs the version-matched asset compiler; it upgrades references raised by
    // hand from the upgrade record, and ends an unfinished upgrade with the Asset Compiler of the references. Null when nothing ran.
    private async Task<bool?> RunActionAsync(
        VersionPickerData data, UpgradeAction action, string version, string solutionPath, SolutionUpgradeState state, OutputChannel channel,
        Func<string, Task> appendLine, CancellationToken cancellationToken)
    {
        async Task ForwardAsync(string line)
        {
            await channel.WriteLineAsync(line);
            await appendLine(line);
        }

        // Confirmed first, as in Game Studio
        var question = action switch
        {
            UpgradeAction.Revert => "Revert the last upgrade? It puts back every file the upgrade changed, in every project, as it was before it. "
                + "The files as they are now are kept in a reverted folder of the backup.",
            UpgradeAction.MarkFinished => $"Mark the last upgrade as finished? Do it once you did by hand every step it left: {string.Join(", ", state.UnfinishedSteps)}.",
            _ => null,
        };
        if (question is not null && !await this.Extensibility.Shell().ShowPromptAsync(question, PromptOptions.OKCancel, cancellationToken))
            return null;

        // Checked again: a Game Studio may have opened the solution while the dialog was open.
        if (RunningGameStudio.Find(solutionPath) is { } gameStudio)
        {
            await appendLine(GameStudioOpenMessage(gameStudio.Description));
            return false;
        }

        var references = state.References.ToNormalizedString();
        var startFromReferences = state.RecordedVersion is not null && data.StartFromReferences;
        (string Title, string[] Arguments) run = action switch
        {
            UpgradeAction.Update when startFromReferences && version == references => ($"Setting the upgrade record to {references}…",
                ["upgrade", solutionPath, "--version", version, "--from", references]),
            UpgradeAction.Update when startFromReferences => ($"Updating to Stride {version}, from {references}…",
                ["upgrade", solutionPath, "--version", version, "--from", references]),
            UpgradeAction.Update when state.RecordedVersion is { } recorded => ($"Updating to Stride {version}, from {recorded.ToNormalizedString()}…",
                ["upgrade", solutionPath, "--version", version]),
            UpgradeAction.Update => ($"Updating to Stride {version}…", ["upgrade", solutionPath, "--version", version]),
            UpgradeAction.Retry => ("Running again the steps left…", ["upgrade", solutionPath, "--version", references, "--retry"]),
            UpgradeAction.MarkFinished => ("Marking the upgrade as finished…", ["upgrade", solutionPath, "--version", references, "--mark-finished"]),
            UpgradeAction.Revert => ("Reverting the last upgrade…", ["upgrade", solutionPath, "--revert"]),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        // Every action but a revert may upgrade, and so fail, or find code steps that can't run: the user is asked then whether to
        // keep the files, or to upgrade without these steps, as Game Studio asks it, when the Asset Compiler of the version can
        // ask. An older one puts the files back, or stops.
        var arguments = action == UpgradeAction.Revert ? run.Arguments : [.. run.Arguments, UpgradeFailureQuestion.Option, CodeStepsQuestion.Option];

        var workingDirectory = Path.GetDirectoryName(solutionPath)!;
        await ForwardAsync(run.Title);
        var started = DateTime.UtcNow;
        var upgrade = await StrideCli.RunAsync(workingDirectory, arguments, cancellationToken, ForwardAsync, AnswerAsync);

        if (SolutionUpgradeState.FindReportWrittenSince(workingDirectory, started) is { } report)
        {
            await ForwardAsync($"The upgrade wrote {report}.");
            data.SetReport(Path.GetRelativePath(workingDirectory, report));
            OpenReport(report, channel);
        }

        if (upgrade.RuntimeMissing)
        {
            await appendLine("This needs the .NET 10 runtime, which wasn't found. Install it from https://dotnet.microsoft.com/download and try again.");
            return false;
        }
        if (!upgrade.Launched)
        {
            await appendLine("Couldn't find the bundled Stride CLI in the extension. Try reinstalling the extension.");
            return false;
        }

        return upgrade.Succeeded;

        async Task<string?> AnswerAsync(string line)
        {
            if (CodeStepsQuestion.TryRead(line) is { } withoutCodeSteps)
            {
                // Closed without a choice, it stops, as Game Studio does
                var codeChoices = new ChoiceResultCollection<bool> { { "Stop", false }, { "Upgrade without migrating code", true } };
                var upgrade = await this.Extensibility.Shell().ShowPromptAsync(CodeStepsUnavailableMessage(withoutCodeSteps), new PromptOptions<bool>(codeChoices, 0, false), cancellationToken);
                await ForwardAsync(upgrade ? "Upgrading without the code steps." : "Stopping the upgrade of these projects.");
                return upgrade ? CodeStepsQuestion.Upgrade : CodeStepsQuestion.Stop;
            }
            if (UpgradeFailureQuestion.TryRead(line) is not { } projects)
                return null;
            // Closed without a choice, it reverts, as Game Studio does
            var choices = new ChoiceResultCollection<bool> { { "Revert", false }, { "Keep", true } };
            var keep = await this.Extensibility.Shell().ShowPromptAsync(UpgradeFailedMessage(projects), new PromptOptions<bool>(choices, 0, false), cancellationToken);
            await ForwardAsync(keep ? "Keeping the files as the upgrade left them." : "Putting back the files the upgrade changed.");
            return keep ? UpgradeFailureQuestion.Keep : UpgradeFailureQuestion.Revert;
        }
    }

    // The question Game Studio asks when the code steps of projects can't run, with why
    private static string CodeStepsUnavailableMessage(IReadOnlyList<CodeStepsQuestion.Project> projects)
    {
        var message = new StringBuilder().AppendLine("The code steps of the upgrade can't run:").AppendLine();
        foreach (var project in projects)
            message.AppendLine($"- {project.Name}: {project.Reason}.");
        message.AppendLine().Append("Stop leaves the projects as they are: update again once the code steps can run. ")
            .Append($"Upgrade without migrating code upgrades them now: then fix their code by hand, from the build errors and the places {SolutionUpgradeState.ReportFileName} lists.");
        return message.ToString();
    }

    // The question Game Studio asks when a step of an upgrade failed, with the steps each project left
    private static string UpgradeFailedMessage(IReadOnlyList<UpgradeFailureQuestion.Project> projects)
    {
        var message = new StringBuilder().AppendLine("The upgrade failed:");
        foreach (var project in projects)
        {
            message.AppendLine().AppendLine(project.Name);
            foreach (var step in project.StepsLeft)
            {
                var status = step.Status switch { "NotRun" => "not run", var other => other.ToLowerInvariant() };
                message.Append($"- {status} {(step.Id is null ? "" : step.Id + " ")}{step.Title}");
                message.AppendLine(step.Id is null && step.Error is not null ? $": {step.Error.ReplaceLineEndings(" ")}" : "");
            }
        }
        message.AppendLine().Append("Revert puts back as it was every file the upgrade changed, in every project: fix the errors of the log, then update again. ")
            .Append($"Keep leaves the files as the upgrade left them: retry the steps left, or do them by hand, as {SolutionUpgradeState.ReportFileName} lists them, then mark the upgrade as finished.");
        return message.ToString();
    }

    // Not awaited: the dialog that asks for it is modal, and must not wait for the editor to open a document.
    private void OpenReport(string report, OutputChannel channel)
    {
        _ = OpenAsync();

        async Task OpenAsync()
        {
            try
            {
                await this.Extensibility.Documents().OpenDocumentAsync(new Uri(report), CancellationToken.None);
            }
            catch (Exception exception)
            {
                await channel.WriteLineAsync($"Couldn't open {report}: {exception.Message}");
            }
        }
    }

    private static IEnumerable<NuGetVersion> ParseVersions(string output)
    {
        foreach (var line in output.Split('\n'))
            if (NuGetVersion.TryParse(line.Trim(), out var version))
                yield return version;
    }

    // The versions to offer from the solution's references; after a hand bump, its references' own version comes first.
    private static void ShowVersions(VersionPickerData data, IReadOnlyList<NuGetVersion> available, SolutionUpgradeState state)
    {
        var raisedByHand = state.RecordedVersion is not null;
        var offered = UpgradeTargets.Offered(available, state.References, raisedByHand);
        data.SetVersions(offered, raisedByHand ? state.References : null, state.References);
    }

    private static string FirstNonEmpty(string first, string second)
        => string.IsNullOrWhiteSpace(first) ? second.Trim() : first.Trim();

    // The versions the package sources offer, of every kind the dialog can show, or null when the fetch fails (the dialog then
    // says why). The nightlies are listed even when the user's NuGet.config lacks their feed: the upgrade to one adds it.
    private static async Task<IReadOnlyList<NuGetVersion>?> FetchVersionsAsync(VersionPickerData data, string workingDirectory, CancellationToken cancellationToken)
    {
        var available = await StrideCli.RunAsync(workingDirectory, ["sdk", "available", "--prerelease", "--nightly", "--local-builds"], cancellationToken);
        if (available.RuntimeMissing)
        {
            data.Fail("This needs the .NET 10 runtime, which wasn't found. Install it from https://dotnet.microsoft.com/download and try again.");
            return null;
        }
        if (!available.Launched)
        {
            data.Fail("Couldn't find the bundled Stride CLI in the extension. Try reinstalling the extension.");
            return null;
        }
        if (!available.Succeeded)
        {
            data.Fail($"Couldn't list available Stride versions:\n{FirstNonEmpty(available.StandardError, available.StandardOutput)}");
            return null;
        }

        return ParseVersions(available.StandardOutput).ToList();
    }
}
