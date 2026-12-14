// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.IO;

namespace Stride.Assets;

/// <summary>
/// Roslyn implementation of <see cref="ICodeUpgradeRunner"/>: opens the solution (already restored at
/// the from-version closure), folds the declared <see cref="CodeStep"/>s over it, and writes the
/// changed source files back. Registered into <see cref="CodeUpgradeRunner.Instance"/> at module init.
/// </summary>
internal sealed class RoslynCodeUpgradeRunner : ICodeUpgradeRunner
{
    // The steps of each pending upgrade, planned once: the session asks about the same upgrades several times before it runs them
    private readonly ConditionalWeakTable<PendingCodeUpgrade, Plan> planned = new();

    public bool HasSourceMigrations(IReadOnlyList<PendingCodeUpgrade> pending) => GetPlans(pending).Count > 0;

    public PackageVersion? FindFirstGate(PendingCodeUpgrade pending) => GetPlan(pending).FirstGate;

    public void ReportPlaces(PendingCodeUpgrade pending, ILogger log)
    {
        if (pending.Report is not { } report)
            return;
        var plan = GetPlan(pending);
        foreach (var (step, id) in plan.Steps)
        {
            if (step.Names is null || report.Find(id) is not { } result)
                continue;
            result.PlacesNotChecked.AddRange(step.Names.SelectMany(name => (plan.Places.GetValueOrDefault(name) ?? []).Select(x => new UpgradeCodePlace(x.Path, x.Line, x.Column, name)))
                .OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Line).ThenBy(x => x.Column));
            if (result.PlacesNotChecked.Count > 0)
                log.Warning($"{id}: Code upgrade: [{pending.ProjectFullPath.GetFileName()}] has what the step \"{step.Title}\" changes at {result.PlacesNotChecked.Count} place(s), which it didn't migrate: fix them by hand. {FormatPlaces(result.PlacesNotChecked)}");
        }
    }

    public bool Run(UFile? solutionPath, IReadOnlyList<PendingCodeUpgrade> pending, UpgradeBackup? backup, ILogger log)
    {
        // If nothing applies, never open the (expensive) workspace — this keeps project-only upgrades at exactly today's cost.
        var plans = GetPlans(pending);
        if (plans.Count == 0)
        {
            log.Info($"Code upgrade: {pending.Count} pending project(s), no applicable source migrations.");
            return true;
        }

        log.Info($"Code upgrade: applying source migrations to {plans.Count} project(s)...");
        foreach (var (item, steps) in plans)
        {
            var places = GetPlan(item).Places;
            foreach (var (step, id) in steps.Where(x => x.Step.Names is not null))
            {
                var found = step.Names.SelectMany(name => places.GetValueOrDefault(name) ?? []).ToList();
                log.Verbose($"{id}: [{item.ProjectFullPath.GetFileName()}] has what the step changes at {found.Count} place(s): {string.Join(", ", found.Take(5).Select(x => $"{Path.GetFileName(x.Path)}({x.Line})"))}");
            }
        }

        try
        {
            // Escape any ambient synchronization context; MSBuildWorkspace is async-heavy.
            return Task.Run(() => RunAsync(solutionPath, plans, backup, log)).GetAwaiter().GetResult();
        }
        catch (NotImplementedException)
        {
            // Unsupported upgrade output (e.g. project-level changes) is an upgrader-authoring error —
            // surface it loudly instead of degrading to a warning.
            throw;
        }
        catch (Exception ex)
        {
            log.Error("Source-code migration could not run (code left unchanged).", ex);
            return false;
        }
    }

    // The pending upgrades that have code steps to run, with these steps
    private List<(PendingCodeUpgrade Pending, List<(CodeStep Step, string Id)> Steps)> GetPlans(IReadOnlyList<PendingCodeUpgrade> pending)
        => pending.Select(item => (Pending: item, GetPlan(item).Steps)).Where(x => x.Steps.Count > 0).ToList();

    private Plan GetPlan(PendingCodeUpgrade item) => planned.GetValue(item, static item => CreatePlan(item));

    /// <summary>
    /// The code steps of the upgrader of <paramref name="item"/> that apply to the version its project is upgraded from, with
    /// their IDs, except those whose names its source files don't have: the report of the project lists them as not needed.
    /// </summary>
    internal static Plan CreatePlan(PendingCodeUpgrade item)
    {
        if (item.Upgrader is not ICodeUpgradeProvider provider)
            return new Plan([], [], null);

        var registry = new UpgradeRegistry();
        provider.DeclareUpgrades(registry);

        // Gate: the change landed at GateVersion, so migrate any project coming from below it.
        var applicable = registry.GetSteps(item.Upgrader.Attribute.Name)
            .Where(step => step.Declaration is CodeStep && item.FromVersion.Version < step.GateVersion.Version)
            .Select(step => (Step: (CodeStep)step.Declaration, step.Id, Gate: step.GateVersion))
            .ToList();
        if (item.SourceFiles is null || applicable.All(x => x.Step.Names is null))
            return new Plan([.. applicable.Select(x => (x.Step, x.Id))], [], applicable.Select(x => x.Gate).Min());

        var files = item.SourceFiles.Where(x => x.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !SymbolRewriteEngine.IsShaderCode(x));
        var places = CodeNameScan.Find(files, applicable.SelectMany(x => x.Step.Names ?? []).ToHashSet(StringComparer.Ordinal));
        var needed = new List<(CodeStep Step, string Id)>();
        PackageVersion? firstGate = null;
        foreach (var (step, id, gate) in applicable)
        {
            if (step.Names is null || step.Names.Any(places.ContainsKey))
            {
                needed.Add((step, id));
                firstGate = firstGate is null || gate < firstGate ? gate : firstGate;
            }
            else if (item.Report?.Find(id) is { Status: UpgradeStepStatus.NotRun } result)
                result.Status = UpgradeStepStatus.NotNeeded;
        }
        return new Plan(needed, places, firstGate);
    }

    /// <summary>
    /// The code steps of a pending upgrade that run, where its code has the names of these steps, and the lowest gate of these
    /// steps (null when none runs).
    /// </summary>
    internal sealed record Plan(List<(CodeStep Step, string Id)> Steps, Dictionary<string, List<CodePlace>> Places, PackageVersion? FirstGate);

    /// <summary>
    /// Folds <paramref name="steps"/> over the project <paramref name="projectId"/>, each on the solution the previous one
    /// left, and reports in <paramref name="report"/> what each did. A step that throws is skipped alone: the others still
    /// apply. A document a step could not change stays as it was before that step, for the rest of the upgrade.
    /// </summary>
    /// <remarks>
    /// To report the changes a step did not make, each step also runs alone on the original solution, once an earlier step
    /// changed it: a change it makes there is made when its own edits in the fold touch that place. The code a step reports
    /// with <see cref="CodeUpgradeUnits.LeftUnchanged"/> in the fold is a change not made too. Against an older build than the
    /// code was written for (see <see cref="UpgraderReport.IsCodeBuildOlder"/>), each change a step makes is reported too, to
    /// review. Where the code may not bind (see <see cref="UpgraderReport.CodeMayNotBind"/>), the places with a name a step
    /// changes that the upgrade left as they were, and whose code doesn't bind, are reported.
    /// </remarks>
    internal static async Task<Solution> ApplyStepsAsync(Solution solution, ProjectId projectId, IReadOnlyList<(CodeStep Step, string Id)> steps,
        UpgraderReport? report, string projectName, ILogger log, CancellationToken cancellationToken)
    {
        IReadOnlyList<ProjectId> targets = [projectId];
        var original = solution;
        var frozen = new HashSet<DocumentId>();
        var foldChanged = false;
        var reviewChanges = report?.IsCodeBuildOlder == true;
        // Each change reported, with its list, its document and its place in the code it was found in, until the fold ends
        var places = new List<(List<UpgradeCodeChange> Changes, int Index, DocumentId Document, int Start, Solution Found)>();
        foreach (var (step, id) in steps)
        {
            var result = report?.Find(id);
            var failedDocuments = new List<(DocumentId Document, Exception Exception)>();
            var leftUnchanged = new List<(DocumentId Document, TextSpan Span, string Change)>();
            Solution upgraded;
            try
            {
                using (CodeUpgradeUnits.Collect((document, exception) => failedDocuments.Add((document, exception)), (document, span, change) => leftUnchanged.Add((document, span, change))))
                    upgraded = await step.Upgrade(solution, targets, cancellationToken);
            }
            catch (Exception e) when (e is not NotImplementedException)
            {
                result?.SetFailed(e);
                log.Warning($"{id}: Code upgrade: the step \"{step.Title}\" of [{projectName}] failed and was skipped; its code is left unchanged.", e);
                continue;
            }

            foreach (var (documentId, exception) in failedDocuments)
            {
                if (!frozen.Add(documentId))
                    continue;
                var path = solution.GetDocument(documentId)?.FilePath ?? documentId.ToString();
                result?.FailedUnits.Add(new UpgradeUnitFailure(path, Exception: exception));
                log.Warning($"{id}: Code upgrade: the step \"{step.Title}\" could not change [{Path.GetFileName(path)}] of [{projectName}]; it is left unchanged for the rest of the upgrade.", exception);
            }
            upgraded = await RestoreDocumentsAsync(upgraded, solution, frozen, cancellationToken);

            var changes = await GetTextChangesAsync(upgraded, solution, cancellationToken);
            if (result is not null)
            {
                result.Edits = changes.Sum(x => x.Value.Count);
                result.ChangedFiles.AddRange(changes.Keys.Select(x => upgraded.GetDocument(x)?.FilePath).OfType<string>());
                if (foldChanged)
                    await AddMissedChangesAsync(result, step, id, original, solution, changes, frozen, targets, places, projectName, log, cancellationToken);
                foreach (var (documentId, span, change) in leftUnchanged)
                {
                    if (frozen.Contains(documentId) || solution.GetDocument(documentId) is not { FilePath: { } path } document)
                        continue;
                    var position = (await document.GetTextAsync(cancellationToken)).Lines.GetLinePosition(span.Start);
                    places.Add((result.MissedChanges, result.MissedChanges.Count, documentId, span.Start, solution));
                    result.MissedChanges.Add(new UpgradeCodeChange(path, position.Line + 1, position.Character + 1, change));
                }
                if (reviewChanges)
                    await AddChangesToReviewAsync(result, solution, changes, places, cancellationToken);
                result.SetRan();
            }
            foldChanged |= changes.Count > 0;
            solution = upgraded;
        }

        // The place of each change reported, in the code the upgrade writes: the steps before and after it moved it
        var finalChanges = new Dictionary<Solution, Dictionary<DocumentId, List<TextChange>>>();
        foreach (var (list, index, documentId, start, found) in places)
        {
            if (solution.GetDocument(documentId) is not { } document)
                continue;
            if (!finalChanges.TryGetValue(found, out var changes))
                finalChanges[found] = changes = await GetTextChangesAsync(solution, found, cancellationToken);
            var place = MapSpan(new TextSpan(start, 0), changes.GetValueOrDefault(documentId) ?? []);
            var position = (await document.GetTextAsync(cancellationToken)).Lines.GetLinePosition(place.Start);
            list[index] = list[index] with { Line = position.Line + 1, Column = position.Character + 1 };
        }

        if (report?.CodeMayNotBind == true)
            await AddPlacesNotCheckedAsync(original, solution, projectId, steps, report, projectName, log, cancellationToken);
        return solution;
    }

    // The most places not checked that the log lists in one line of a step
    private const int MaxPlacesInLog = 100;

    // Reports, per step, the places of the code of the project with a name it changes that the upgrade left as they were, and
    // whose code doesn't bind with the build the steps ran against, or without the packages they ran without. A place bound to
    // another symbol, such as a member of the user's own, is not what the step changes.
    private static async Task AddPlacesNotCheckedAsync(Solution original, Solution upgraded, ProjectId projectId, IReadOnlyList<(CodeStep Step, string Id)> steps,
        UpgraderReport report, string projectName, ILogger log, CancellationToken cancellationToken)
    {
        var named = steps.Where(x => x.Step.Names is not null && report.Find(x.Id) is not null).ToList();
        if (named.Count == 0 || original.GetProject(projectId) is not { } project)
            return;
        var names = named.SelectMany(x => x.Step.Names!).ToHashSet(StringComparer.Ordinal);
        var where = string.Join(" and ", new[]
        {
            report.CodeBuildMayLackApi ? $"with [{report.CodeBuild}], the build its code steps ran against" : null,
            report.PackagesLeftOut.Count > 0 ? $"without {string.Join(", ", report.PackagesLeftOut.Select(x => $"[{x}]"))}, which its restore lacks" : null,
        }.OfType<string>());
        var changes = await GetTextChangesAsync(upgraded, original, cancellationToken);
        var places = new Dictionary<string, List<UpgradeCodePlace>>(StringComparer.Ordinal);
        foreach (var document in project.Documents)
        {
            if (document.FilePath is null || await document.GetSyntaxRootAsync(cancellationToken) is not { } root || upgraded.GetDocument(document.Id) is not { } upgradedDocument)
                continue;
            var changed = changes.GetValueOrDefault(document.Id) ?? [];
            SemanticModel? model = null;
            SourceText? upgradedText = null;
            // Tokens only: the names in comments and documentation comments are not code
            foreach (var token in root.DescendantTokens())
            {
                if (!token.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(token.ValueText) || changed.Any(x => x.Span.IntersectsWith(token.Span)))
                    continue;
                model ??= await document.GetSemanticModelAsync(cancellationToken);
                if (model is null || Binds(model, token, cancellationToken))
                    continue;
                upgradedText ??= await upgradedDocument.GetTextAsync(cancellationToken);
                var position = upgradedText.Lines.GetLinePosition(MapSpan(new TextSpan(token.SpanStart, 0), changed).Start);
                if (!places.TryGetValue(token.ValueText, out var list))
                    places[token.ValueText] = list = [];
                list.Add(new UpgradeCodePlace(document.FilePath, position.Line + 1, position.Character + 1, token.ValueText));
            }
        }

        foreach (var (step, id) in named)
        {
            var result = report.Find(id)!;
            result.PlacesNotChecked.AddRange(step.Names!.SelectMany(x => places.GetValueOrDefault(x) ?? []).OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Line).ThenBy(x => x.Column));
            if (result.PlacesNotChecked.Count == 0)
                continue;
            log.Warning($"{id}: Code upgrade: [{projectName}] has what the step \"{step.Title}\" changes at {result.PlacesNotChecked.Count} place(s) whose code doesn't bind {where}: check them by hand. {FormatPlaces(result.PlacesNotChecked)}");
        }
    }

    // The places of a line of the log: the first MaxPlacesInLog of them
    private static string FormatPlaces(List<UpgradeCodePlace> places)
        => string.Join(", ", places.Take(MaxPlacesInLog).Select(x => $"{Path.GetFileName(x.Path)}({x.Line},{x.Column}) {x.Name}")) + (places.Count > MaxPlacesInLog ? ", …" : "");

    // Whether the name of a token binds: a reference to a symbol, or the declaration of a member that overrides one. A name the
    // code declares otherwise is its own.
    private static bool Binds(SemanticModel model, SyntaxToken token, CancellationToken cancellationToken)
    {
        switch (token.Parent)
        {
            case SimpleNameSyntax name:
                var info = model.GetSymbolInfo(name, cancellationToken);
                return info.Symbol is not null || !info.CandidateSymbols.IsEmpty;
            case { } declaration when model.GetDeclaredSymbol(declaration, cancellationToken) is { IsOverride: true } symbol:
                return symbol switch
                {
                    IMethodSymbol method => method.OverriddenMethod is not null,
                    IPropertySymbol property => property.OverriddenProperty is not null,
                    IEventSymbol @event => @event.OverriddenEvent is not null,
                    _ => true,
                };
            default:
                return true;
        }
    }

    // Reports each change of a step, made on the code of input, to review; places gets their places in that code
    private static async Task AddChangesToReviewAsync(UpgradeStepResult result, Solution input, Dictionary<DocumentId, List<TextChange>> changes,
        List<(List<UpgradeCodeChange> Changes, int Index, DocumentId Document, int Start, Solution Found)> places, CancellationToken cancellationToken)
    {
        foreach (var (documentId, documentChanges) in changes)
        {
            if (input.GetDocument(documentId) is not { FilePath: { } path } document)
                continue;
            var text = await document.GetTextAsync(cancellationToken);
            foreach (var change in documentChanges)
            {
                var start = ToWords(text, change).Span.Start;
                var position = text.Lines.GetLinePosition(start);
                places.Add((result.ChangesToReview, result.ChangesToReview.Count, documentId, start, input));
                result.ChangesToReview.Add(new UpgradeCodeChange(path, position.Line + 1, position.Character + 1, DescribeChange(text, change)));
            }
        }
    }

    // Runs the step alone on the original solution, and reports each change it makes there whose place, after the edits of the
    // earlier steps, none of its own edits in the fold touches; places gets their places in the original code
    private static async Task AddMissedChangesAsync(UpgradeStepResult result, CodeStep step, string id, Solution original, Solution input,
        Dictionary<DocumentId, List<TextChange>> foldChanges, HashSet<DocumentId> frozen, IReadOnlyList<ProjectId> targets,
        List<(List<UpgradeCodeChange> Changes, int Index, DocumentId Document, int Start, Solution Found)> places, string projectName, ILogger log, CancellationToken cancellationToken)
    {
        Dictionary<DocumentId, List<TextChange>> intended;
        try
        {
            // What it leaves unchanged here, it reports in the fold
            using (CodeUpgradeUnits.Collect((_, _) => { }, (_, _, _) => { }))
                intended = await GetTextChangesAsync(await step.Upgrade(original, targets, cancellationToken), original, cancellationToken);
        }
        catch (Exception e) when (e is not NotImplementedException)
        {
            log.Verbose($"{id}: Code upgrade: the step \"{step.Title}\" could not run alone on the code of [{projectName}], to find the changes it did not make: {e.Message}");
            return;
        }

        var earlierChanges = await GetTextChangesAsync(input, original, cancellationToken);
        foreach (var (documentId, changes) in intended)
        {
            if (frozen.Contains(documentId) || original.GetDocument(documentId) is not { FilePath: { } path } document)
                continue;

            var text = await document.GetTextAsync(cancellationToken);
            var made = foldChanges.GetValueOrDefault(documentId) ?? [];
            var earlier = earlierChanges.GetValueOrDefault(documentId) ?? [];
            foreach (var change in changes)
            {
                // The code an earlier step deleted is no longer there to change
                if (earlier.Any(x => string.IsNullOrWhiteSpace(x.NewText) && x.Span.Contains(change.Span)))
                    continue;
                var place = MapSpan(change.Span, earlier);
                if (made.Any(x => x.Span.IntersectsWith(place)))
                    continue;
                var start = ToWords(text, change).Span.Start;
                var position = text.Lines.GetLinePosition(start);
                places.Add((result.MissedChanges, result.MissedChanges.Count, documentId, start, original));
                result.MissedChanges.Add(new UpgradeCodeChange(path, position.Line + 1, position.Character + 1, DescribeChange(text, change)));
            }
        }
    }

    /// <summary>
    /// The place of <paramref name="span"/> of a text, after <paramref name="changes"/> of that text (in order, not overlapping):
    /// a span that a change rewrote covers what the change wrote.
    /// </summary>
    internal static TextSpan MapSpan(TextSpan span, IReadOnlyList<TextChange> changes)
    {
        return TextSpan.FromBounds(Map(span.Start, start: true), Math.Max(Map(span.Start, start: true), Map(span.End, start: false)));

        int Map(int position, bool start)
        {
            var shift = 0;
            foreach (var change in changes)
            {
                var newLength = change.NewText?.Length ?? 0;
                if (change.Span.End <= position && !(start && change.Span.IsEmpty && change.Span.Start == position))
                {
                    shift += newLength - change.Span.Length;
                    continue;
                }
                if (change.Span.Start < position)
                    return change.Span.Start + shift + (start ? 0 : newLength);
                break;
            }
            return position + shift;
        }
    }

    // The documents of solution that are in documentIds, put back as they are in previous
    private static async Task<Solution> RestoreDocumentsAsync(Solution solution, Solution previous, HashSet<DocumentId> documentIds, CancellationToken cancellationToken)
    {
        foreach (var documentId in documentIds)
        {
            if (previous.GetDocument(documentId) is { } document && solution.GetDocument(documentId) is { } changed && changed != document)
                solution = solution.WithDocumentText(documentId, await document.GetTextAsync(cancellationToken));
        }
        return solution;
    }

    // The text changes of each document that solution changed from previous
    private static async Task<Dictionary<DocumentId, List<TextChange>>> GetTextChangesAsync(Solution solution, Solution previous, CancellationToken cancellationToken)
    {
        var result = new Dictionary<DocumentId, List<TextChange>>();
        foreach (var documentId in solution.GetChanges(previous).GetProjectChanges().SelectMany(x => x.GetChangedDocuments()))
        {
            if (solution.GetDocument(documentId) is not { } document || previous.GetDocument(documentId) is not { } previousDocument)
                continue;
            var changes = (await document.GetTextChangesAsync(previousDocument, cancellationToken)).ToList();
            if (changes.Count > 0)
                result[documentId] = changes;
        }
        return result;
    }

    // The length a change shows of the code, on one line
    private const int ChangeDescriptionLength = 80;

    /// <summary>
    /// A change of <paramref name="text"/> in one line: <c>fmt.IsSRgb() → fmt.IsSRgb</c>, <c>add [EffectKeys]</c> or
    /// <c>remove buffer.Reload = null;</c>.
    /// </summary>
    internal static string DescribeChange(SourceText text, TextChange change)
    {
        change = ToWords(text, change);
        var before = OneLine(text.ToString(change.Span));
        var after = OneLine(change.NewText ?? "");
        return (before.Length, after.Length) switch
        {
            (0, _) => $"add {after}",
            (_, 0) => $"remove {before}",
            _ => $"{before} → {after}",
        };

        static string OneLine(string code)
        {
            var line = string.Join(' ', code.Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            return line.Length <= ChangeDescriptionLength ? line : line[..(ChangeDescriptionLength - 1)] + "…";
        }
    }

    // The change of whole words: the diff keeps what an identifier shares with the new one (Old → Other is ld → ther). A side of
    // the change that is no part of a word, such as the end of an added line, takes no word of the code.
    private static TextChange ToWords(SourceText text, TextChange change)
    {
        var removed = text.ToString(change.Span);
        var added = change.NewText ?? "";
        var start = change.Span.Start;
        if ((removed.Length > 0 && IsWordPart(removed[0])) || (added.Length > 0 && IsWordPart(added[0])))
        {
            while (start > 0 && IsWordPart(text[start - 1]))
                start--;
        }
        var end = change.Span.End;
        if ((removed.Length > 0 && IsWordPart(removed[^1])) || (added.Length > 0 && IsWordPart(added[^1])))
        {
            while (end < text.Length && IsWordPart(text[end]))
                end++;
        }
        return new TextChange(TextSpan.FromBounds(start, end), text.ToString(TextSpan.FromBounds(start, change.Span.Start)) + change.NewText + text.ToString(TextSpan.FromBounds(change.Span.End, end)));

        static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c == '_';
    }

    // Returns false, having written nothing, when the workspace lacks a project
    private static async Task<bool> RunAsync(UFile? solutionPath, List<(PendingCodeUpgrade Pending, List<(CodeStep Step, string Id)> Steps)> plans, UpgradeBackup? backup, ILogger log)
    {
        var cancellationToken = CancellationToken.None;

        // The restore's own messages (NuGet audit, ...) are logged by the restore; replayed here they read as failures
        using var workspace = MSBuildWorkspace.Create(new Dictionary<string, string>(VSProjectHelper.OutOfSupportFrameworkProperties) { ["EmitAssetsLogMessages"] = "false" });
        if (solutionPath is not null)
        {
            // Solution-coordinated upgrade: open the whole solution (one consistent old closure), then the projects added to
            // the session since the solution file was saved
            await workspace.OpenSolutionAsync(solutionPath.ToOSPath(), cancellationToken: cancellationToken);
            foreach (var (pendingItem, _) in plans)
            {
                var projectOsPath = pendingItem.ProjectFullPath.ToOSPath();
                if (!workspace.CurrentSolution.Projects.Any(x => PathsEqual(x.FilePath, projectOsPath)))
                    await workspace.OpenProjectAsync(projectOsPath, cancellationToken: cancellationToken);
            }
        }
        else
        {
            // Standalone upgrade (no solution): open each pending project directly into the workspace.
            foreach (var (pendingItem, _) in plans)
                await workspace.OpenProjectAsync(pendingItem.ProjectFullPath.ToOSPath(), cancellationToken: cancellationToken);
        }

        var originalSolution = ParseDocumentationComments(workspace.CurrentSolution);

        foreach (var diagnostic in workspace.Diagnostics)
        {
            // Surface workspace failures (e.g. a project that wouldn't load) so a no-op migration is
            // diagnosable; routine messages stay verbose.
            if (diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
                log.Warning($"Code upgrade workspace: {diagnostic.Message}");
            else
                log.Verbose($"Code upgrade workspace: {diagnostic.Message}");
        }

        var projectIds = new List<ProjectId>();
        foreach (var (pendingItem, _) in plans)
        {
            var projectOsPath = pendingItem.ProjectFullPath.ToOSPath();
            var project = originalSolution.Projects.FirstOrDefault(x => PathsEqual(x.FilePath, projectOsPath));
            if (project is null)
            {
                log.Error($"Code upgrade: project [{pendingItem.ProjectFullPath.GetFileName()}] not found in the workspace; no source code is migrated.");
                return false;
            }
            projectIds.Add(project.Id);
        }

        var solution = originalSolution;
        foreach (var ((pendingItem, steps), projectId) in plans.Zip(projectIds))
            solution = await ApplyStepsAsync(solution, projectId, steps, pendingItem.Report, pendingItem.ProjectFullPath.GetFileName(), log, cancellationToken);

        var changedCount = await WriteChangedDocumentsAsync(solution, originalSolution, [.. plans.Select(x => x.Pending.Report)], backup, log, cancellationToken);
        if (changedCount > 0)
            log.Info($"Code upgrade: migrated {changedCount} source file(s).");
        return true;
    }

    /// <summary>
    /// Writes back the documents of <paramref name="solution"/> that changed from <paramref name="originalSolution"/>, each in
    /// the encoding of its file. A file that can't be written stays as it was: the steps of <paramref name="reports"/> that
    /// changed it report it left unchanged.
    /// </summary>
    /// <returns>The number of files written.</returns>
    internal static async Task<int> WriteChangedDocumentsAsync(Solution solution, Solution originalSolution, IReadOnlyList<UpgraderReport?> reports, UpgradeBackup? backup, ILogger log, CancellationToken cancellationToken)
    {
        var changedCount = 0;
        foreach (var projectChanges in solution.GetChanges(originalSolution).GetProjectChanges())
        {
            // We persist changed .cs text only; reject any other project change rather than drop it silently.
            EnsureNoUnsupportedChanges(projectChanges);

            foreach (var documentId in projectChanges.GetChangedDocuments())
            {
                var newDocument = solution.GetDocument(documentId);
                var oldDocument = originalSolution.GetDocument(documentId);
                if (newDocument?.FilePath is null)
                    continue;

                var newText = await newDocument.GetTextAsync(cancellationToken);
                var oldText = oldDocument is not null ? await oldDocument.GetTextAsync(cancellationToken) : null;
                var encoding = oldText?.Encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

                try
                {
                    // Snapshot the original before overwriting it (copy-on-write; no-op when no backup is armed).
                    backup?.Snapshot(newDocument.FilePath);

                    using var writer = new StreamWriter(newDocument.FilePath, append: false, encoding);
                    newText.Write(writer, cancellationToken);
                }
                catch (Exception e)
                {
                    log.Warning($"Code upgrade: could not write migrated file [{newDocument.FilePath}]; left unchanged.", e);
                    foreach (var step in reports.OfType<UpgraderReport>().SelectMany(x => x.Steps).Where(x => x.ChangedFiles.Contains(newDocument.FilePath, StringComparer.OrdinalIgnoreCase)))
                    {
                        step.ChangedFiles.RemoveAll(x => string.Equals(x, newDocument.FilePath, StringComparison.OrdinalIgnoreCase));
                        step.FailedUnits.Add(new UpgradeUnitFailure(newDocument.FilePath, Exception: e));
                        step.SetRan();
                    }
                    continue;
                }

                log.Info($"Code upgrade: migrated [{Path.GetFileName(newDocument.FilePath)}]");
                changedCount++;
            }
        }
        return changedCount;
    }

    /// <summary>
    /// Parses the documentation comments of the projects that generate no documentation file, which the workspace opens with
    /// these comments as plain text: the upgrades then see the references in them, and the compiler counts the usings they need.
    /// </summary>
    internal static Solution ParseDocumentationComments(Solution solution)
    {
        foreach (var projectId in solution.ProjectIds)
        {
            if (solution.GetProject(projectId)?.ParseOptions is CSharpParseOptions { DocumentationMode: DocumentationMode.None } parseOptions)
                solution = solution.WithProjectParseOptions(projectId, parseOptions.WithDocumentationMode(DocumentationMode.Parse));
        }
        return solution;
    }

    // Enumerates the full ProjectChanges surface except GetChangedDocuments (the only delta the runner persists);
    // anything else would need workspace.TryApplyChanges() to reach the .csproj, so fail loud instead of dropping it.
    private static void EnsureNoUnsupportedChanges(ProjectChanges projectChanges)
    {
        if (projectChanges.GetAddedDocuments().Any()
            || projectChanges.GetRemovedDocuments().Any()
            || projectChanges.GetChangedAdditionalDocuments().Any()
            || projectChanges.GetAddedAdditionalDocuments().Any()
            || projectChanges.GetRemovedAdditionalDocuments().Any()
            || projectChanges.GetChangedAnalyzerConfigDocuments().Any()
            || projectChanges.GetAddedAnalyzerConfigDocuments().Any()
            || projectChanges.GetRemovedAnalyzerConfigDocuments().Any()
            || projectChanges.GetAddedMetadataReferences().Any()
            || projectChanges.GetRemovedMetadataReferences().Any()
            || projectChanges.GetAddedProjectReferences().Any()
            || projectChanges.GetRemovedProjectReferences().Any()
            || projectChanges.GetAddedAnalyzerReferences().Any()
            || projectChanges.GetRemovedAnalyzerReferences().Any())
        {
            throw new NotImplementedException(
                $"Code upgrade for [{projectChanges.NewProject.Name}] produced changes other than regular document " +
                "text (added/removed docs, references, etc.); the runner persists changed .cs text only.");
        }
    }

    private static bool PathsEqual(string? a, string? b)
    {
        if (a is null || b is null)
            return false;
        return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }
}
