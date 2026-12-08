// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Documents;
using Microsoft.VisualStudio.Extensibility.Languages;
using Microsoft.VisualStudio.ProjectSystem.Query;
using Microsoft.VisualStudio.RpcContracts.DiagnosticManagement;
using Range = Microsoft.VisualStudio.RpcContracts.Utilities.Range;

namespace Stride.VisualStudio.Commands;

/// <summary>
/// Shows in the Error List, while a Stride solution is open, the upgrade steps its projects still have to do: those an upgrade
/// kept unfinished, and those skipped by references raised by hand. The build of the projects warns about the same steps
/// (Stride.Upgrade.targets), but only once it ran.
/// </summary>
internal sealed class UpgradeStatusReporter : IDisposable
{
    // An upgrade writes the project files of the solution one after the other: the warnings are read again once they settle
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);

    private readonly VisualStudioExtensibility extensibility;
    private readonly DiagnosticsReporter diagnostics;
    // One refresh at a time: each replaces the warnings of the one before
    private readonly SemaphoreSlim refreshing = new(1, 1);
    private readonly HashSet<Uri> reportedFiles = [];
    private string? solutionPath;
    private FileSystemWatcher? watcher;
    private CancellationTokenSource? settling;

    public UpgradeStatusReporter(VisualStudioExtensibility extensibility)
    {
        this.extensibility = extensibility;
        diagnostics = extensibility.Languages().GetDiagnosticsReporter("Stride.UpgradeStatus");
    }

    /// <summary>Shows the warnings of the solution open now, then follows the solutions opened and closed.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        extensibility.Workspaces().QueryableSpaceChanged += OnSolutionChangedAsync;
        var solutions = await extensibility.Workspaces().QuerySolutionAsync(solution => solution.With(s => s.Path), cancellationToken);
        await SetSolutionAsync(solutions.FirstOrDefault()?.Path, cancellationToken);
    }

    private Task OnSolutionChangedAsync(ProjectQueryableSpaceChangedEventArgs e) => SetSolutionAsync(e.SolutionPath, CancellationToken.None);

    private async Task SetSolutionAsync(string? path, CancellationToken cancellationToken)
    {
        path = string.IsNullOrEmpty(path) ? null : path;
        if (!string.Equals(path, solutionPath, StringComparison.OrdinalIgnoreCase))
        {
            solutionPath = path;
            watcher?.Dispose();
            watcher = path is not null ? WatchProjectFiles(Path.GetDirectoryName(path)!) : null;
        }
        await RefreshQuietlyAsync(cancellationToken);
    }

    // The project files under the folder of the solution: Game Studio, the CLI or an edit by hand change their records
    private FileSystemWatcher WatchProjectFiles(string folder)
    {
        var projectFiles = new FileSystemWatcher(folder, "*.csproj")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
        };
        projectFiles.Changed += (_, _) => RefreshOnceSettled();
        projectFiles.Created += (_, _) => RefreshOnceSettled();
        projectFiles.Deleted += (_, _) => RefreshOnceSettled();
        projectFiles.Renamed += (_, _) => RefreshOnceSettled();
        projectFiles.EnableRaisingEvents = true;
        return projectFiles;
    }

    private void RefreshOnceSettled()
    {
        var token = new CancellationTokenSource();
        Interlocked.Exchange(ref settling, token)?.Cancel();
        _ = RefreshAfterAsync(token.Token);

        async Task RefreshAfterAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(SettleTime, cancellationToken);
                await RefreshQuietlyAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // A later change refreshes
            }
        }
    }

    // Best-effort: a project that can't be read now has its warnings from the build
    private async Task RefreshQuietlyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
        }
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await refreshing.WaitAsync(cancellationToken);
        try
        {
            var warnings = solutionPath is { } solution ? await ReadWarningsAsync(solution, cancellationToken) : [];
            foreach (var file in reportedFiles)
                await diagnostics.ClearDiagnosticsAsync(file, cancellationToken);
            reportedFiles.Clear();

            if (warnings.Count > 0)
                await diagnostics.ReportDiagnosticsAsync(warnings.Select(ToDiagnostic), cancellationToken);
            reportedFiles.UnionWith(warnings.Select(warning => new Uri(warning.ProjectFile)));
        }
        finally
        {
            refreshing.Release();
        }
    }

    private static async Task<IReadOnlyList<UpgradeWarning>> ReadWarningsAsync(string solutionPath, CancellationToken cancellationToken)
    {
        if (await StrideVersionResolver.ResolveVersionAsync(solutionPath, cancellationToken) is not { } references)
            return [];
        var steps = UpgradeStep.ReadStride(Path.GetDirectoryName(solutionPath)!, references);
        var projects = await StrideVersionResolver.EnumerateProjectsAsync(solutionPath, cancellationToken);
        return projects.SelectMany(project => UpgradeWarning.Of(project, UpgradeRecord.Read(project), references, steps)).ToList();
    }

    // On the line of the upgrade record, which double-clicking the warning opens
    private static DocumentDiagnostic ToDiagnostic(UpgradeWarning warning)
    {
        var line = Math.Max(warning.Line - 1, 0);
        return new DocumentDiagnostic(new Uri(warning.ProjectFile), new Range(line, 0, line, 0), warning.Message)
        {
            ErrorCode = warning.Code,
            HelpLink = warning.HelpLink?.AbsoluteUri,
            Severity = DiagnosticSeverity.Warning,
            ProviderName = "Stride",
        };
    }

    public void Dispose()
    {
        extensibility.Workspaces().QueryableSpaceChanged -= OnSolutionChangedAsync;
        settling?.Cancel();
        watcher?.Dispose();
        diagnostics.Dispose();
        refreshing.Dispose();
    }
}
