// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#:package Anthropic@12.58.0
#:property PublishAot=false

// Triage for stride3d/stride PRs and issues, run by .github/workflows/triage.yml. See README.md next to this file.
//
// It reads PRs and issues through the GitHub API, as data: it never checks out or runs PR code.
// Claude only returns values from fixed lists (labels, missing-info keys, issue numbers it was given);
// every comment is built here from fixed sentences, so the text of a PR or issue cannot make it post anything else.
// The one free text, a draft of an upgrade guide section, is posted on its own PR as a code block.

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Beta.Messages;

var positional = new List<string>();
string? repoArg = null, actor = null;
var parallel = 2;
DateTimeOffset? since = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--dry-run": Run.DryRun = true; break;
        case "--no-ai": Run.NoAi = true; break;
        case "--claude-cli": Run.ClaudeCli = true; break;
        case "--repo": repoArg = args[++i]; break;
        case "--actor": actor = args[++i]; break;
        case "--parallel": parallel = int.Parse(args[++i]); break;
        case "--since": since = DateTimeOffset.Parse(args[++i]); break;
        default: positional.Add(args[i]); break;
    }
}

var repo = repoArg ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "stride3d/stride";
var config = Config.Load(Path.Combine(Run.Dir, "config.json"));
var github = new GitHub(repo);
var triage = new Triage(github, config);

try
{
    switch (positional.FirstOrDefault())
    {
        case "pr" when positional.Count == 2: await triage.PullRequest(int.Parse(positional[1]), labels: true); break;
        case "status" when positional.Count == 2: await triage.PullRequest(int.Parse(positional[1]), labels: false); break;
        case "status" when positional.Count == 1: await triage.AllStatus(); break;
        case "issue" when positional.Count == 2: await triage.Issue(int.Parse(positional[1])); break;
        case "issue-update" when positional.Count == 2: await triage.IssueUpdate(int.Parse(positional[1]), actor); break;
        case "weekly" when positional.Count == 1: await triage.Weekly(); break;
        case "backfill" when positional.Count == 2: await triage.Backfill(positional[1], parallel); break;
        case "regressions" when positional.Count == 2: await triage.Regressions(positional[1], since, parallel); break;
        case "report" when positional.Count == 2: triage.Report(positional[1]); break;
        case "apply" when positional.Count == 2: await triage.Apply(positional[1]); break;
        default:
            Console.Error.WriteLine("""
                Usage: dotnet run triage.cs -- <command> [--dry-run] [--no-ai | --claude-cli] [--repo owner/name] [--actor login]
                  pr <N>             area, type and CI suite labels (once, if none), then status labels
                  status [<N>]       status labels of one PR, or of all open PRs
                  issue <N>          labels, missing-info check and possible duplicates of a new issue
                  issue-update <N>   removes needs-info when the reporter (--actor) added what was missing
                  weekly             nudges and the digest issue
                  backfill <plan>    classifies the open PRs and issues with no area or type label, changes nothing:
                                     writes <plan> (a JSON line per item, a rerun skips what is in it) and <plan>.md
                  regressions <plan> like backfill, for the regression label only: open bugs without it (--since a date)
                  report <plan>      writes <plan>.md again (split in several files when too long for a comment)
                  apply <plan>       adds the plan's labels, except where someone set an area or type since
                --parallel <N> runs backfill on N items at a time (default 2).
                --dry-run writes what it would do to the output and the job summary, and changes nothing.
                --claude-cli asks Claude through the local `claude` CLI (its login, for example a subscription) instead of ANTHROPIC_API_KEY.
                """);
            return 2;
    }
}
finally
{
    if (Ai.Usage is { } usage)
        Run.Log(usage);
    Run.Flush();
}
return Run.Failed ? 1 : 0;

static class Run
{
    public static bool DryRun, NoAi, ClaudeCli, Failed;
    public static readonly string Dir = Path.GetDirectoryName(ThisFile())!;
    static readonly List<string> summary = [];

    public static void Log(string line)
    {
        Console.WriteLine(line);
        summary.Add(line);
    }

    public static void Error(string line, Exception? ex = null)
    {
        Failed = true;
        Console.Error.WriteLine(ex == null ? line : $"{line}: {ex}");
        summary.Add($"**Error:** {line}{(ex == null ? "" : $": {ex.Message}")}");
    }

    static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    public static void Flush()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } path && summary.Count > 0)
            File.AppendAllText(path, (DryRun ? "**Dry run: nothing was changed.**\n\n" : "") + string.Join("\n", summary) + "\n");
    }
}

sealed class Triage(GitHub github, Config config)
{
    const string NudgeMarker = "<!-- stride-triage:nudge -->";
    const string ConflictMarker = "<!-- stride-triage:conflicts -->";
    const string ConflictLabel = "has-conflicts";
    const string IssueMarker = "<!-- stride-triage:issue -->";
    const string DigestMarker = "<!-- stride-triage:digest -->";
    const string GuideMarker = "<!-- stride-triage:upgrade-guide -->";
    // In a review of a reviewer bot whose AI review found nothing blocking: its comments are optional, a maintainer reviews next
    const string NothingBlockingMarker = "<!-- stride-review:nothing-blocking -->";

    static readonly Dictionary<string, string> MissingText = new()
    {
        ["version"] = "the Stride version you use (for example 4.4.1, or the commit if you build Stride from source)",
        ["platform"] = "the platform where it happens (Windows, Linux, macOS, Android, iOS)",
        ["graphics_api"] = "the graphics API (Direct3D 11, Direct3D 12, Vulkan or OpenGL)",
        ["repro"] = "steps to reproduce it, or a small project that shows the problem",
        ["log"] = "the error message, log or callstack (a .txt file is fine)",
    };

    HashSet<string>? repoLabels;

    // PRs

    public async Task PullRequest(int number, bool labels)
    {
        var pr = await github.PullRequest(number);
        if (pr == null)
        {
            Run.Log($"#{number}: not a PR, or not found.");
            return;
        }
        if (labels && !pr.IsDraft)
            await Labels(pr);
        await ApplyStatus(pr);
    }

    public async Task AllStatus()
    {
        var prs = await github.OpenPullRequests();
        Run.Log($"{prs.Count} open PRs.");
        for (var attempt = 1; ; attempt++)
        {
            foreach (var pr in prs)
            {
                try
                {
                    await ApplyStatus(pr);
                }
                catch (Exception ex)
                {
                    Run.Error($"#{pr.Number}: status", ex);
                }
            }
            // After a push to master, GitHub computes the merge state again, starting when someone asks for it: look again soon
            var unknown = prs.Where(x => x.Mergeable == "UNKNOWN").Select(x => x.Number).ToHashSet();
            if (unknown.Count == 0 || attempt == 3)
                break;
            await Task.Delay(TimeSpan.FromSeconds(30));
            prs = [.. (await github.OpenPullRequests()).Where(x => unknown.Contains(x.Number))];
        }
    }

    async Task Labels(Pr pr)
    {
        var (add, suites, _, guideDraft) = await PlanLabels(pr, suites: true);
        await AddLabels(pr.Number, add, $"#{pr.Number} {pr.Title}");
        await AddLabels(pr.Number, suites, $"#{pr.Number} CI suites", startsWorkflows: true);
        if (guideDraft != null)
            await AskForGuideSection(pr, [.. add.Where(x => x is "breaking-change" or "behavioral-change")], guideDraft);
    }

    // A breaking or behavioral change has its section in the upgrade guide (or an upgrade step), written with the change:
    // the release notes list the sections that cite the PRs of the release. One comment, with Claude's draft as code, so
    // that its text, which the PR's own text can steer, shows only as a block to copy: no link, mention or markup.
    async Task AskForGuideSection(Pr pr, List<string> flags, string draft)
    {
        if (pr.AuthorIsBot || pr.BotComments.Any(x => x.Body.Contains(GuideMarker, StringComparison.Ordinal)))
            return;
        var version = await github.FileText("sources/shared/SharedAssemblyInfo.cs", pr.Base) is { } info
            && Regex.Match(info, @"const string MajorMinor = ""(\d+\.\d+)""") is { Success: true } m ? m.Groups[1].Value : null;
        var page = version != null ? $"docs/upgrade/{version}.md" : "the page of its version in docs/upgrade/";
        var pageLink = version != null ? $"[{page}](https://github.com/{github.Repo}/blob/{pr.Base}/{page})" : page;
        var what = flags.Contains("breaking-change")
            ? "existing projects may no longer build or load after this change"
            : "existing projects may behave differently after this change";
        var body = new StringBuilder()
            .AppendLine($"@{pr.Author}, this PR is labeled {string.Join(" and ", flags.Select(x => $"`{x}`"))}: {what}. Such a change gets a section in the upgrade guide, in the same PR: under **Needs your review** in {pageLink}, as a `####` section under the `### <Area>` heading the draft names (add the heading when the page has none), unless an upgrade step makes the change for users (then the step's own section, under **Upgrade steps**). The section says what changed, how a developer notices it, and what to do, and its last line, `Changed by [#{pr.Number}](https://github.com/{github.Repo}/pull/{pr.Number}).`, is how the release notes find it. See [docs/README.md](https://github.com/{github.Repo}/blob/master/docs/README.md).")
            .AppendLine()
            .AppendLine("If the label is wrong, say so here and a maintainer removes it.");
        // Four backticks: the draft's own code blocks can't close the block, and a longer fence in it is cut down
        var code = Regex.Replace(Truncate(draft.Trim(), 6000), "`{4,}", "```");
        if (code.Length > 0)
            body.AppendLine()
                .AppendLine("A draft to start from, written by Claude from the diff. Check it before you use it:")
                .AppendLine()
                .AppendLine("````markdown")
                .AppendLine(code.Replace("#PR", $"#{pr.Number}").Replace("PR_URL", $"https://github.com/{github.Repo}/pull/{pr.Number}"))
                .AppendLine("````");
        body.AppendLine().AppendLine(GuideMarker)
            .Append("<sub>Posted by the triage workflow when it labels a PR breaking or behavioral and the PR doesn't change docs/upgrade/.</sub>");
        var text = body.ToString();
        await Write($"#{pr.Number}: ask for the upgrade guide section\n{string.Join("\n", text.Split('\n').Select(x => "> " + x))}", () => github.Comment(pr.Number, text));
    }

    bool HasArea(IEnumerable<string> labels) => labels.Any(x => x.StartsWith("area-", StringComparison.Ordinal));
    bool HasPrType(IEnumerable<string> labels) => labels.Any(x => config.PrTypes.Contains(x) || x == "new-feature");
    bool HasIssueType(IEnumerable<string> labels) => labels.Any(config.IssueTypes.Contains);

    // The labels to add to a PR, the CI suite labels to add when `suites`, Claude's reason, and when it adds
    // breaking-change or behavioral-change to a PR that doesn't change the upgrade guide, Claude's draft of its section
    async Task<(List<string> Add, List<string> Suites, string Reason, string? GuideDraft)> PlanLabels(Pr pr, bool suites)
    {
        var hasArea = HasArea(pr.Labels);
        var hasType = HasPrType(pr.Labels);
        // Once someone added or removed a suite label, the suites are theirs to pick
        var pickSuites = suites && !pr.Labels.Concat(pr.LabelsRemoved).Any(config.SuiteLabels.Contains);
        if (hasArea && hasType && !pickSuites)
            return ([], [], "already has an area and a type", null);
        var reason = "";
        string? guideDraft = null;
        var suiteLabels = new List<string>();

        var files = await github.PullRequestFiles(pr.Number);
        var pathAreas = Areas(files);
        var areas = pathAreas.Select(x => x.Area).ToList();
        string? type = null;
        var flags = new List<string>();

        if (Run.NoAi || !Ai.Available)
        {
            Run.Log($"#{pr.Number}: no Claude call ({Ai.Missing}), areas from paths only.");
        }
        else
        {
            var diff = await github.PullRequestDiff(pr.Number, files);
            var truncated = diff.Length > config.MaxDiffChars;
            var input = new StringBuilder()
                .AppendLine("<pr>")
                .AppendLine($"title: {pr.Title}")
                .AppendLine($"author: {pr.Author}")
                .AppendLine($"base branch: {pr.Base}")
                .AppendLine("description:")
                .AppendLine(Truncate(pr.Body, 8000))
                .AppendLine("</pr>")
                .AppendLine($"<path_areas>{(pathAreas.Count == 0 ? "none" : string.Join(", ", pathAreas.Select(x => $"{x.Area} ({x.Share:P0})")))}</path_areas>")
                .AppendLine($"<files count=\"{files.Count}\">")
                .AppendJoin("\n", files.Take(300).Select(x => $"{x.Status} {x.Path} (+{x.Additions} -{x.Deletions})")).AppendLine()
                .AppendLine("</files>")
                .AppendLine($"<diff truncated=\"{(truncated ? "yes, the rest is left out" : "no")}\">")
                .AppendLine(truncated ? diff[..config.MaxDiffChars] : diff)
                .AppendLine("</diff>")
                .ToString();
            var result = await Ai.Classify(config, "pr-labels.md", input, new JsonObject
            {
                ["areas"] = EnumArray(config.AreaLabels),
                ["type"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. config.PrTypes.Select(x => JsonValue.Create(x))]) },
                ["breaking_change"] = new JsonObject { ["type"] = "boolean" },
                ["behavioral_change"] = new JsonObject { ["type"] = "boolean" },
                ["performance"] = new JsonObject { ["type"] = "boolean" },
                ["platforms"] = EnumArray(config.Platforms),
                ["suites"] = EnumArray(config.SuiteLabels),
                ["upgrade_guide_draft"] = new JsonObject { ["type"] = "string" },
                ["reason"] = new JsonObject { ["type"] = "string" },
            });
            var aiAreas = Strings(result["areas"]).Where(config.AreaLabels.Contains).Distinct().Take(3).ToList();
            if (aiAreas.Count > 0)
                areas = aiAreas;
            type = (string?)result["type"] is { } t && config.PrTypes.Contains(t) ? t : null;
            if (result["breaking_change"]?.GetValue<bool>() == true) flags.Add("breaking-change");
            if (result["behavioral_change"]?.GetValue<bool>() == true) flags.Add("behavioral-change");
            if (result["performance"]?.GetValue<bool>() == true) flags.Add("performance");
            flags.AddRange(Strings(result["platforms"]).Where(config.Platforms.Contains).Distinct());
            if (pickSuites)
                suiteLabels.AddRange(Strings(result["suites"]).Where(config.SuiteLabels.Contains).Distinct());
            reason = (string?)result["reason"] ?? "";
            Run.Log($"#{pr.Number}: Claude: {reason}{Answer(result)}");
            if (flags.Any(x => x is "breaking-change" or "behavioral-change" && !pr.Labels.Contains(x))
                && !files.Any(x => x.Path.StartsWith("docs/upgrade/", StringComparison.Ordinal)))
                guideDraft = (string?)result["upgrade_guide_draft"] ?? "";
        }

        var add = new List<string>();
        if (!hasArea) add.AddRange(areas);
        if (!hasType && type != null) add.Add(type);
        add.AddRange(flags.Where(x => !pr.Labels.Contains(x)));
        return ([.. add.Distinct()], suiteLabels, reason, guideDraft);
    }

    List<(string Area, double Share)> Areas(List<PrFile> files)
    {
        var weights = new Dictionary<string, double>();
        foreach (var file in files)
        {
            var rule = config.Areas.FirstOrDefault(x => x.Pattern.IsMatch(file.Path) || (file.PreviousPath != null && x.Pattern.IsMatch(file.PreviousPath)));
            if (rule.Area != null)
                weights[rule.Area] = weights.GetValueOrDefault(rule.Area) + file.Additions + file.Deletions + 1;
        }
        // A sample or docs page that comes with a change is not what the PR is about
        if (weights.Keys.Any(x => !config.CompanionAreas.Contains(x)))
            foreach (var area in config.CompanionAreas)
                weights.Remove(area);
        var total = weights.Values.Sum();
        return [.. weights.Select(x => (x.Key, x.Value / total)).Where(x => x.Item2 >= config.AreaShare).OrderByDescending(x => x.Item2).Take(3)];
    }

    async Task ApplyStatus(Pr pr)
    {
        if (pr.Mergeable == "UNKNOWN")
        {
            Run.Log($"#{pr.Number}: GitHub has not computed the merge state yet, the next run will look again.");
            return;
        }
        // Contributors cannot add labels: a reply of the author that says no-nudge adds the label for them
        if (RepliedNoNudge(pr) && !pr.Labels.Contains("no-nudge"))
            await AddLabels(pr.Number, ["no-nudge"], $"#{pr.Number}: @{pr.Author} replied no-nudge");
        await ApplyConflicts(pr);
        var (label, why) = await Status(pr);
        var current = pr.Labels.Where(config.StatusLabels.ContainsKey).ToList();
        if (current.Count == (label == null ? 0 : 1) && (label == null || current.Contains(label)))
            return;

        await EnsureLabels([.. config.StatusLabels.Keys]);
        foreach (var old in current.Where(x => x != label))
            await Write($"#{pr.Number}: remove `{old}`", () => github.RemoveLabel(pr.Number, old));
        if (label != null && !current.Contains(label))
            await Write($"#{pr.Number}: `{label}` ({why})", () => github.AddLabels(pr.Number, [label]));
    }

    // GitHub notifies nobody when changes merged in the base give a PR conflicts: the label shows them, and once they are a
    // day old a comment tells the author. One comment while the label stays on (new conflicts on top of old ones get
    // none), and at most one a week.
    async Task ApplyConflicts(Pr pr)
    {
        var conflicting = pr.Mergeable == "CONFLICTING";
        var labeled = pr.Labels.Contains(ConflictLabel);
        if (conflicting && !labeled)
            await AddLabels(pr.Number, [ConflictLabel], $"#{pr.Number}");
        else if (!conflicting && labeled)
            await Write($"#{pr.Number}: remove `{ConflictLabel}`", () => github.RemoveLabel(pr.Number, ConflictLabel));

        var now = DateTimeOffset.UtcNow;
        if (!conflicting || !labeled || !pr.LabelAdded.TryGetValue(ConflictLabel, out var labeledAt) || pr.IsDraft || pr.AuthorIsBot || NoAuthorNudge(pr))
            return;
        // A draft with conflicts gets its day after it is marked ready
        var since = labeledAt > pr.ReadyAt ? labeledAt : pr.ReadyAt;
        var nudges = pr.BotComments.Where(x => x.Body.Contains(ConflictMarker, StringComparison.Ordinal)).ToList();
        if ((now - since).TotalHours < config.ConflictNudgeHours
            || nudges.Any(x => x.At >= labeledAt || (now - x.At).TotalDays < config.ConflictNudgeMinDays))
            return;

        var body = $"@{pr.Author}, this PR has merge conflicts with `{pr.Base}`: changes merged there since your last update touch the same lines. GitHub does not send a notification for this, so here is one. Could you rebase it on `{pr.Base}`, or merge `{pr.Base}` into it? If a conflict is not clear, just ask here and a maintainer can help."
            + $"\n\n{ConflictMarker}\n<sub>Posted by the triage workflow after a PR has had conflicts for {config.ConflictNudgeHours} hours, once until they are solved. {StopAuthorNudges(pr)}</sub>";
        var hours = (int)(now - since).TotalHours;
        if (config.NudgeConflicts)
            await Write($"#{pr.Number}: conflicts nudge ({hours} hours)", () => github.Comment(pr.Number, body));
        else
            Run.Log($"#{pr.Number}: would nudge on conflicts ({hours} hours), off in config.json:\n> {body.Split('\n')[0]}");
    }

    bool RepliedNoNudge(Pr pr) => pr.Comments.Any(x => x.Author == pr.Author
        && x.Body.Split('\n').Any(line => line.Trim().Trim('`').Equals("no-nudge", StringComparison.OrdinalIgnoreCase)));

    // The nudges to the author: off with the label, a no-nudge reply, or for the authors who follow their PRs another way
    bool NoAuthorNudge(Pr pr) => pr.Labels.Contains("no-nudge") || RepliedNoNudge(pr) || config.NoNudgeAuthors.Contains(pr.Author);

    // Only maintainers can edit the config
    string StopAuthorNudges(Pr pr) => "To stop these on this PR, reply `no-nudge`."
        + (config.ReviewerAssociations.Contains(pr.AuthorAssociation)
            ? $" Maintainer, and you follow your PRs another way? Add yourself to `noNudgeAuthors` in [config.json](https://github.com/{github.Repo}/blob/master/.github/triage/config.json) to stop them on all your PRs."
            : "");

    // Who has the ball: the author after a maintainer reviewed later than the author's last push or reply, otherwise the reviewers
    async Task<(string? Label, string Why)> Status(Pr pr)
    {
        if (pr.IsDraft)
            return (null, "draft");
        if (pr.Mergeable == "CONFLICTING")
            return ("waiting-on-author", "merge conflicts");

        var lastReview = MaintainerReviews(pr).MaxBy(x => x.At);
        // A push that only rebased the PR is not the author's turn ending (PR stacks rebase often): the review still holds
        var rebased = lastReview != null && lastReview.At <= pr.LastAuthorActivity && await OnlyRebased(pr, lastReview);
        var authorActivity = rebased ? lastReview!.At : pr.LastAuthorActivity;
        // A status label a person set counts like a review: it stays until the author's next push or reply, or the next review
        var manual = pr.LabelEvents.Where(x => config.StatusLabels.ContainsKey(x.Label)).MaxBy(x => x.At);
        if (manual != null && manual.At > authorActivity && (lastReview == null || manual.At > lastReview.At))
            return (manual.Label, $"set by @{manual.By}{(rebased ? ", then only rebased" : "")}");
        if (lastReview != null && (lastReview.At > pr.LastAuthorActivity || rebased))
        {
            if (lastReview.Bot && lastReview.State == "COMMENTED" && lastReview.Body.Contains(NothingBlockingMarker, StringComparison.Ordinal))
                return ("waiting-on-review", $"@{lastReview.Author} found nothing blocking, a maintainer reviews next{(rebased ? ", then only rebased" : "")}");
            if (lastReview.State != "APPROVED")
                return ("waiting-on-author", $"@{lastReview.Author} reviewed after the last push or reply{(rebased ? ", then only rebased" : "")}");
            if (pr.ReviewDecision == "CHANGES_REQUESTED")
                return ("waiting-on-review", "approved, but another reviewer still requests changes");
            if (pr.CiNeedsApproval)
                return ("waiting-on-review", "approved, CI runs wait for a maintainer to approve them");
            return pr.Ci switch
            {
                "SUCCESS" or null => ("ready-to-merge", $"approved by @{lastReview.Author}{(rebased ? ", then only rebased" : "")}, CI green"),
                "FAILURE" or "ERROR" => ("waiting-on-author", "approved, but CI fails"),
                _ => ("waiting-on-review", "approved, CI still running"),
            };
        }
        return ("waiting-on-review", lastReview == null ? "no review yet" : "the author pushed or replied after the last review");
    }

    // The author only force pushed since the review (no reply, no added commit), and the push changed no commit, only the
    // base it is on
    async Task<bool> OnlyRebased(Pr pr, Review review)
    {
        if (review.Commit is not { } reviewed || reviewed == pr.Head || pr.LastForcePush is not { } forced || forced < review.At || forced.AddMinutes(1) < pr.LastPush
            || pr.Comments.Concat(pr.Reviews.Select(x => new Comment(x.Author, x.At, ""))).Any(x => x.Author == pr.Author && x.At >= review.At))
            return false;
        try
        {
            return await github.SameCommits(pr.Number, reviewed, pr.Head);
        }
        catch (HttpRequestException e)
        {
            Run.Log($"#{pr.Number}: could not compare with the reviewed commit: {e.Message}");
            return false;
        }
    }

    // A bot's review counts only for the bots maintainers review through (an App that posts what a maintainer checked)
    IEnumerable<Review> MaintainerReviews(Pr pr) => pr.Reviews.Where(x => x.Author != pr.Author
        && (x.Bot ? config.ReviewerBots.Contains(x.Author.Replace("[bot]", "")) : config.ReviewerAssociations.Contains(x.Association)));

    // Weekly: nudges and the digest

    public async Task Weekly()
    {
        var now = DateTimeOffset.UtcNow;
        var prs = await github.OpenPullRequests();
        var noReviewer = new List<(Pr Pr, int Days)>();
        var ready = new List<(Pr Pr, int Days)>();
        var stale = new List<(Pr Pr, int Days, string Status)>();

        foreach (var pr in prs.Where(x => !x.IsDraft))
        {
            var (label, _) = await Status(pr);
            var quiet = (int)(now - pr.LastHumanActivity).TotalDays;
            var reviewers = pr.ReviewRequests.Concat(pr.Assignees).Where(x => x != pr.Author).Distinct().ToList();
            var hasReviewer = reviewers.Count > 0 || pr.TeamReviewRequests.Count > 0 || MaintainerReviews(pr).Any();

            if (label == "waiting-on-review" && !hasReviewer && (now - pr.ReadyAt).TotalDays >= config.NoReviewerDays)
                noReviewer.Add((pr, (int)(now - pr.ReadyAt).TotalDays));
            // Merging is the maintainers' step: the digest lists these, no nudge
            if (label == "ready-to-merge")
            {
                ready.Add((pr, quiet));
                continue;
            }
            if (quiet < config.StaleDays)
                continue;

            stale.Add((pr, quiet, label == "waiting-on-author" ? $"waiting on @{pr.Author}" : reviewers.Count > 0 ? $"waiting on {string.Join(", ", reviewers.Select(x => "@" + x))}" : "waiting on a review"));
            if (pr.Labels.Contains("no-nudge") || pr.BotComments.Any(x => x.Body.Contains(NudgeMarker, StringComparison.Ordinal) && x.At > pr.LastHumanActivity))
                continue;

            string? body = null;
            var enabled = false;
            if (label == "waiting-on-review" && reviewers.Count > 0)
            {
                enabled = config.NudgeReviewers;
                body = $"{string.Join(" ", reviewers.Select(x => "@" + x))}, this PR has been waiting on your review for {quiet} days. Are you still planning to look at it? If not, no problem: feel free to unassign yourself or remove the review request, so someone else can pick it up.";
            }
            else if (label == "waiting-on-author" && !NoAuthorNudge(pr))
            {
                enabled = config.NudgeAuthors;
                body = $"@{pr.Author}, any plans to continue this PR? It has been quiet for {quiet} days. If you are busy, no problem: just let us know, a maintainer can take it over, or we can close it for now and reopen it later.";
            }
            if (body == null)
                continue;
            body += $"\n\n{NudgeMarker}\n<sub>Posted by the triage workflow, once per quiet period. {(label == "waiting-on-author" ? StopAuthorNudges(pr) : "To stop these on this PR, add the `no-nudge` label.")}</sub>";
            if (enabled)
                await Write($"#{pr.Number}: nudge ({quiet} days quiet)", () => github.Comment(pr.Number, body));
            else
                Run.Log($"#{pr.Number}: would nudge ({quiet} days quiet), off in config.json:\n> {body.Split('\n')[0]}");
        }

        await Digest(noReviewer, ready, stale);
    }

    async Task Digest(List<(Pr Pr, int Days)> noReviewer, List<(Pr Pr, int Days)> ready, List<(Pr Pr, int Days, string Status)> stale)
    {
        static string Line(Pr pr, string detail) => $"- #{pr.Number} {pr.Title.Replace("\n", " ")} (@{pr.Author}, {detail})";
        var body = new StringBuilder()
            .AppendLine(DigestMarker)
            .AppendLine($"<!-- no-reviewer: {string.Join(",", noReviewer.Select(x => x.Pr.Number))} -->")
            .AppendLine($"Updated every Monday by the [triage workflow](../blob/master/.github/triage/README.md). Last update: {DateTimeOffset.UtcNow:yyyy-MM-dd}.")
            .AppendLine()
            .AppendLine($"### No reviewer yet ({noReviewer.Count})")
            .AppendLine($"Ready for review for {config.NoReviewerDays}+ days, nobody requested, assigned or reviewed. Pick one up, or request a review from someone who knows the area.")
            .AppendJoin("\n", noReviewer.OrderByDescending(x => x.Days).Select(x => Line(x.Pr, $"{x.Days} days"))).AppendLine()
            .AppendLine()
            .AppendLine($"### Approved, not merged ({ready.Count})")
            .AppendJoin("\n", ready.OrderByDescending(x => x.Days).Select(x => Line(x.Pr, $"quiet for {x.Days} days"))).AppendLine()
            .AppendLine()
            .AppendLine($"### Quiet for {config.StaleDays}+ days ({stale.Count})")
            .AppendJoin("\n", stale.OrderByDescending(x => x.Days).Select(x => Line(x.Pr, $"{x.Days} days, {x.Status}"))).AppendLine()
            .ToString();

        if (!config.Digest)
        {
            Run.Log($"Digest (off in config.json, not posted):\n\n{body}");
            return;
        }

        await EnsureLabels(["triage-digest"]);
        var issue = await github.DigestIssue();
        if (issue == null)
        {
            await Write("create the digest issue", () => github.CreateIssue("PR triage", body, ["triage-digest"]));
            return;
        }
        await Write($"update the digest issue #{issue.Value.Number}", () => github.UpdateIssueBody(issue.Value.Number, body));

        if (config.DigestMentionTeam is { Length: > 0 } team)
        {
            var before = Regex.Match(issue.Value.Body, @"<!-- no-reviewer: ([\d,]*) -->").Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var added = noReviewer.Where(x => !before.Contains(x.Pr.Number.ToString())).Select(x => $"#{x.Pr.Number}").ToList();
            if (added.Count > 0)
                await Write($"mention @{team} on the digest", () => github.Comment(issue.Value.Number, $"@{team} new PRs without a reviewer: {string.Join(", ", added)}"));
        }
    }

    // Issues

    public async Task Issue(int number)
    {
        var issue = await github.Issue(number);
        if (issue == null || issue.AuthorIsBot || issue.Labels.Contains("triage-digest"))
            return;

        var result = await ClassifyIssue(issue);
        if (result == null)
            return;
        var (type, areas, platforms, regression, missing, duplicates, _) = result.Value;

        var add = new List<string>();
        var remove = new List<string>();
        if (!issue.Labels.Any(x => x.StartsWith("area-", StringComparison.Ordinal)))
            add.AddRange(areas);
        add.AddRange(platforms.Where(x => !issue.Labels.Contains(x)));
        if (regression && !issue.Labels.Contains("regression"))
            add.Add("regression");
        // The template sets the type: replace it when the reporter picked the wrong template
        if (type != null && !issue.Labels.Contains(type))
        {
            add.Add(type);
            remove.AddRange(issue.Labels.Where(config.IssueTypes.Contains));
        }
        var isMaintainer = config.ReviewerAssociations.Contains(issue.Association);
        if (missing.Count > 0 && !isMaintainer)
            add.Add("needs-info");

        await AddLabels(number, add, $"issue #{number} {issue.Title}");
        foreach (var label in remove)
            await Write($"issue #{number}: remove `{label}`", () => github.RemoveLabel(number, label));

        if (issue.Comments.Any(x => x.Body.Contains(IssueMarker, StringComparison.Ordinal)) || ((missing.Count == 0 || isMaintainer) && duplicates.Count == 0))
            return;

        var body = new StringBuilder();
        if (missing.Count > 0 && !isMaintainer)
        {
            body.AppendLine("Thanks for the report! To help us look into it, could you add:").AppendLine();
            foreach (var key in missing)
                body.AppendLine($"- {MissingText[key]}");
            body.AppendLine().AppendLine("You can edit the issue or reply here.").AppendLine();
        }
        if (duplicates.Count > 0)
            body.AppendLine($"This looks related to {string.Join(", ", duplicates.Select(x => $"#{x}"))}, it may help to have a look there too.").AppendLine();
        body.AppendLine(IssueMarker).Append("<sub>Posted by the triage workflow. Maintainers decide what happens with the issue.</sub>");
        var text = body.ToString();
        await Write($"issue #{number}: comment\n{string.Join("\n", text.Split('\n').Select(x => "> " + x))}", () => github.Comment(number, text));
    }

    public async Task IssueUpdate(int number, string? actor)
    {
        var issue = await github.Issue(number);
        if (issue == null || !issue.Labels.Contains("needs-info"))
            return;
        if (actor != issue.Author)
        {
            Run.Log($"issue #{number}: updated by @{actor}, not by the reporter, nothing to check.");
            return;
        }
        var result = await ClassifyIssue(issue);
        if (result is { Missing.Count: 0 })
            await Write($"issue #{number}: the reporter added what was missing, remove `needs-info`", () => github.RemoveLabel(number, "needs-info"));
        else if (result != null)
            Run.Log($"issue #{number}: still missing {string.Join(", ", result.Value.Missing)}, no new comment.");
    }

    async Task<(string? Type, List<string> Areas, List<string> Platforms, bool Regression, List<string> Missing, List<int> Duplicates, string Reason)?> ClassifyIssue(IssueInfo issue, bool searchDuplicates = true)
    {
        if (Run.NoAi || !Ai.Available)
        {
            Run.Log($"issue #{issue.Number}: no Claude call ({Ai.Missing}), nothing to do.");
            return null;
        }

        var candidates = searchDuplicates ? await github.SearchIssues(issue.Number, issue.Title) : [];
        var input = new StringBuilder()
            .AppendLine("<issue>")
            .AppendLine($"title: {issue.Title}")
            .AppendLine($"labels: {string.Join(", ", issue.Labels)}")
            .AppendLine("text:")
            .AppendLine(Truncate(issue.Body, 20000));
        foreach (var comment in issue.Comments.Where(x => x.Author == issue.Author))
            input.AppendLine($"reply from the reporter, {comment.At:yyyy-MM-dd}:").AppendLine(Truncate(comment.Body, 5000));
        input.AppendLine("</issue>").AppendLine("<candidates>");
        foreach (var c in candidates)
            input.AppendLine($"#{c.Number} [{c.State}] {c.Title}: {Truncate(c.Body, 400).Replace('\n', ' ')}");
        input.AppendLine("</candidates>");

        var result = await Ai.Classify(config, "issue-triage.md", input.ToString(), new JsonObject
        {
            ["type"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. config.IssueTypes.Select(x => JsonValue.Create(x))]) },
            ["areas"] = EnumArray(config.AreaLabels),
            ["platforms"] = EnumArray(config.Platforms),
            ["regression"] = new JsonObject { ["type"] = "boolean" },
            ["missing"] = EnumArray(MissingText.Keys),
            ["duplicates"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" } },
            ["reason"] = new JsonObject { ["type"] = "string" },
        });
        Run.Log($"issue #{issue.Number}: Claude: {result["reason"]}{Answer(result)}");

        var type = (string?)result["type"] is { } t && config.IssueTypes.Contains(t) ? t : null;
        var areas = Strings(result["areas"]).Where(config.AreaLabels.Contains).Distinct().Take(3).ToList();
        var platforms = Strings(result["platforms"]).Where(config.Platforms.Contains).Distinct().ToList();
        var regression = type == "bug" && result["regression"]?.GetValue<bool>() == true;
        var missing = type == "bug" ? Strings(result["missing"]).Where(MissingText.ContainsKey).Distinct().ToList() : [];
        var known = candidates.Select(x => x.Number).ToHashSet();
        var duplicates = (result["duplicates"]?.AsArray() ?? []).Select(x => x?.GetValue<int>() ?? 0).Where(known.Contains).Distinct().Take(3).ToList();
        return (type, areas, platforms, regression, missing, duplicates, (string?)result["reason"] ?? "");
    }

    // Backfill: labels for the open PRs and issues that have none yet, as a plan to check first and apply later

    // One JSON line per item, written as soon as it is classified: a rerun skips what is in the plan already
    public async Task Backfill(string planPath, int parallel)
    {
        var work = new List<(string Kind, int Number, Func<Task<JsonObject>> Plan)>();

        foreach (var pr in (await github.OpenPullRequests()).Where(x => !x.IsDraft && !(HasArea(x.Labels) && HasPrType(x.Labels))))
            work.Add(("pr", pr.Number, async () =>
            {
                // No suite labels: each would start a CI run on an old PR
                var (add, _, reason, _) = await PlanLabels(pr, suites: false);
                return Planned("pr", pr.Number, pr.Title, add, reason);
            }));
        foreach (var issue in (await github.OpenIssues()).Where(x => !x.AuthorIsBot && !x.Labels.Contains("triage-digest") && !(HasArea(x.Labels) && HasIssueType(x.Labels))))
            work.Add(("issue", issue.Number, async () =>
            {
                // The backlog only gets labels: no comment, no needs-info, and an existing type stays
                var result = await ClassifyIssue(issue, searchDuplicates: false);
                var add = new List<string>();
                if (result is { } r)
                {
                    if (!HasArea(issue.Labels)) add.AddRange(r.Areas);
                    if (!HasIssueType(issue.Labels) && r.Type != null) add.Add(r.Type);
                    add.AddRange(r.Platforms.Where(x => !issue.Labels.Contains(x)));
                }
                return Planned("issue", issue.Number, issue.Title, add, result?.Reason ?? "");
            }));

        await RunPlan(planPath, work, parallel);
    }

    // The regression label came after the backfill: the open bugs that do not have it, with only that label in the plan
    public async Task Regressions(string planPath, DateTimeOffset? since, int parallel)
    {
        var work = new List<(string Kind, int Number, Func<Task<JsonObject>> Plan)>();
        foreach (var issue in (await github.OpenIssues()).Where(x => x.Labels.Contains("bug") && !x.Labels.Contains("regression") && x.CreatedAt >= (since ?? DateTimeOffset.MinValue)))
            work.Add(("issue", issue.Number, async () =>
            {
                var result = await ClassifyIssue(issue, searchDuplicates: false);
                return Planned("issue", issue.Number, issue.Title, result is { Regression: true } ? ["regression"] : [], result?.Reason ?? "");
            }));
        await RunPlan(planPath, work, parallel);
    }

    async Task RunPlan(string planPath, List<(string Kind, int Number, Func<Task<JsonObject>> Plan)> work, int parallel)
    {
        var done = ReadPlan(planPath).Select(x => $"{x["kind"]}#{x["number"]}").ToHashSet();
        work.RemoveAll(x => done.Contains($"{x.Kind}#{x.Number}"));
        Run.Log($"Backfill: {work.Count} items to classify ({done.Count} already in {planPath}).");
        var gate = new object();
        var finished = 0;
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = parallel }, async (item, _) =>
        {
            try
            {
                var line = (await item.Plan()).ToJsonString();
                lock (gate)
                {
                    File.AppendAllText(planPath, line + "\n");
                    Console.WriteLine($"[{++finished}/{work.Count}] {item.Kind} #{item.Number}");
                }
            }
            catch (Exception ex)
            {
                // Not in the plan: the next run tries it again
                lock (gate)
                    Run.Error($"{item.Kind} #{item.Number}", ex);
            }
        });
        Report(planPath);
    }

    static JsonObject Planned(string kind, int number, string title, List<string> add, string reason) => new()
    {
        ["kind"] = kind,
        ["number"] = number,
        ["title"] = title,
        ["add"] = new JsonArray([.. add.Distinct().Select(x => JsonValue.Create(x))]),
        ["reason"] = reason,
    };

    static List<JsonNode> ReadPlan(string path) =>
        File.Exists(path) ? [.. File.ReadLines(path).Where(x => x.Trim().Length > 0).Select(x => JsonNode.Parse(x)!)] : [];

    // Markdown for a PR comment, split in parts that fit in a GitHub comment (65,536 characters)
    public void Report(string planPath)
    {
        var plan = ReadPlan(planPath);
        // A #123 or an @name in a title would also link or ping: as code they do neither
        static string Title(JsonNode x)
        {
            var title = ((string)x["title"]!).Replace("\n", " ").Replace("`", "'");
            if (title.Length > 70)
                title = title[..70] + "…";
            return Regex.Replace(title, @"[#@][\w-]+", m => $"`{m.Value}`").Replace("|", "\\|");
        }
        static List<string> Add(JsonNode x) => [.. x["add"]!.AsArray().Select(y => (string)y!)];
        var labeled = plan.Where(x => Add(x).Count > 0).ToList();

        var head = new StringBuilder()
            .AppendLine("### Trial run on the open PRs and issues")
            .AppendLine()
            .AppendLine($"Here is what the triage workflow would label today, for the open PRs and issues that have no area or type yet: **{labeled.Count(x => (string)x["kind"]! == "pr")} PRs and {labeled.Count(x => (string)x["kind"]! == "issue")} issues** ({plan.Count - labeled.Count} more were checked and get nothing). Nothing is changed yet: after merging, `apply` adds exactly these labels, and skips anything labeled by hand in the meantime.")
            .AppendLine()
            .AppendLine("Old issues only get labels: no comment, no `needs-info`, and an existing type stays. Spot something wrong in your area? Say it here and it gets fixed before applying.")
            .AppendLine()
            // Plain #123 would add a "mentioned this" line to the timeline of every issue listed
            .AppendLine("Numbers are written as code so this comment does not show up in each issue's timeline.")
            .AppendLine()
            .AppendLine("| Label | PRs | Issues |")
            .AppendLine("|---|---|---|");
        foreach (var label in labeled.SelectMany(Add).Distinct().OrderBy(x => x))
            head.AppendLine($"| `{label}` | {labeled.Count(x => (string)x["kind"]! == "pr" && Add(x).Contains(label))} | {labeled.Count(x => (string)x["kind"]! == "issue" && Add(x).Contains(label))} |");

        var sections = new List<string> { head.ToString() };
        var prs = labeled.Where(x => (string)x["kind"]! == "pr").OrderBy(x => (int)x["number"]!).ToList();
        if (prs.Count > 0)
            sections.Add("#### PRs\n\n| PR | Title | Adds |\n|---|---|---|\n" + string.Join("\n", prs.Select(x => $"| `#{x["number"]}` | {Title(x)} | {string.Join(", ", Add(x).Select(y => $"`{y}`"))} |")) + "\n");
        // Issues grouped by their first area, so a maintainer of an area can check their part
        foreach (var group in labeled.Where(x => (string)x["kind"]! == "issue").GroupBy(x => Add(x).FirstOrDefault(y => y.StartsWith("area-", StringComparison.Ordinal)) ?? "no new area").OrderBy(x => x.Key))
            sections.Add($"#### Issues: {group.Key} ({group.Count()})\n\n" + string.Join("\n", group.OrderBy(x => (int)x["number"]!).Select(x => $"- `#{x["number"]}` {Title(x)}: {string.Join(", ", Add(x).Select(y => $"`{y}`"))}")) + "\n");

        var parts = new List<StringBuilder> { new() };
        foreach (var section in sections)
        {
            if (parts[^1].Length + section.Length > 60000)
                parts.Add(new StringBuilder());
            parts[^1].AppendLine(section);
        }
        for (var i = 0; i < parts.Count; i++)
        {
            var path = Path.ChangeExtension(planPath, parts.Count == 1 ? ".md" : $".{i + 1}.md");
            File.WriteAllText(path, (parts.Count > 1 ? $"*Part {i + 1} of {parts.Count}*\n\n" : "") + parts[i]);
            Run.Log($"Report: {path} ({parts[i].Length} characters)");
        }
    }

    // Applies a plan: adds its labels, except where someone set an area or a type since, and skips closed items
    public async Task Apply(string planPath)
    {
        repoLabels ??= await github.Labels();
        if (repoLabels.Contains("area-AI") && !repoLabels.Contains("area-Navigation"))
            throw new InvalidOperationException("Rename area-AI to area-Navigation first (gh label edit area-AI --name area-Navigation), so the issues that have it keep it.");
        foreach (var item in ReadPlan(planPath))
        {
            var number = (int)item["number"]!;
            var add = item["add"]!.AsArray().Select(x => (string)x!).ToList();
            if (add.Count == 0)
                continue;
            var (open, labels) = await github.IssueLabels(number);
            if (!open)
                continue;
            var isPr = (string)item["kind"]! == "pr";
            if (HasArea(labels)) add.RemoveAll(x => x.StartsWith("area-", StringComparison.Ordinal));
            if (isPr ? HasPrType(labels) : HasIssueType(labels)) add.RemoveAll(x => (isPr ? config.PrTypes : config.IssueTypes).Contains(x));
            add.RemoveAll(labels.Contains);
            await AddLabels(number, add, $"{item["kind"]} #{number}");
            // Stay under GitHub's limit on write requests
            if (!Run.DryRun && add.Count > 0)
                await Task.Delay(1000);
        }
    }

    // Helpers

    // startsWorkflows: the labels' `labeled` events must start workflows (the CI suite labels)
    async Task AddLabels(int number, List<string> labels, string what, bool startsWorkflows = false)
    {
        labels = [.. labels.Distinct()];
        if (labels.Count == 0)
            return;
        await EnsureLabels(labels);
        if (startsWorkflows && !github.StartsWorkflows)
            Run.Log($"#{number}: no SUITE_LABELS_TOKEN, so these labels start their suites only at the PR's next push.");
        await Write($"{what}: add {string.Join(", ", labels.Select(x => $"`{x}`"))}", () => github.AddLabels(number, labels, startsWorkflows));
    }

    // Creates the labels this workflow owns when the repo does not have them yet. Other labels (areas, types) must exist.
    async Task EnsureLabels(List<string> labels)
    {
        repoLabels ??= await github.Labels();
        foreach (var label in labels.Where(x => !repoLabels.Contains(x)))
        {
            var spec = config.StatusLabels.GetValueOrDefault(label) ?? config.OtherLabels.GetValueOrDefault(label)
                ?? throw new InvalidOperationException($"Label `{label}` does not exist in the repo.");
            await Write($"create the label `{label}`", () => github.CreateLabel(label, spec.Color, spec.Description));
            repoLabels.Add(label);
        }
    }

    static async Task Write(string what, Func<Task> action)
    {
        if (Run.DryRun)
        {
            Run.Log($"would {what}");
            return;
        }
        await action();
        Run.Log(what);
    }


    // A dry run also shows the whole answer, to compare it with the labels people set
    static string Answer(JsonNode result) => Run.DryRun ? $"\n  answer: {new JsonObject(result.AsObject().Where(x => x.Key != "reason").Select(x => KeyValuePair.Create(x.Key, x.Value?.DeepClone()))).ToJsonString()}" : "";

    static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "\n[...]";

    static JsonObject EnumArray(IEnumerable<string> values) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. values.Select(x => JsonValue.Create(x))]) },
    };

    static IEnumerable<string> Strings(JsonNode? node) => node?.AsArray().Select(x => (string?)x).OfType<string>() ?? [];
}

static class Ai
{
    public static bool Available => Run.ClaudeCli || Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 };

    public static string Missing => Run.NoAi ? "--no-ai" : "no ANTHROPIC_API_KEY and no --claude-cli";

    // Dollars per million input and output tokens, for the estimated cost of the API calls
    static readonly Dictionary<string, (decimal Input, decimal Output)> Prices = new()
    {
        ["claude-opus-5-5"] = (4m, 20m),
        ["claude-sonnet-5-5"] = (2m, 10m),
        ["claude-haiku-5-5"] = (0.10m, 0.50m),
    };
    static readonly Lock usageLock = new();
    static int calls;
    static long inputTokens, outputTokens;
    static decimal cost;
    static bool costUnknown;

    // The Claude calls of this run, for the summary; null when there was none
    public static string? Usage
    {
        get
        {
            lock (usageLock)
                return calls == 0 ? null : FormattableString.Invariant(
                    $"**Claude**: {calls} call(s), {inputTokens} input + {outputTokens} output tokens, {(costUnknown ? "at least" : "estimated")} ${cost:F3}");
        }
    }

    static void AddUsage(long input, long output, decimal? callCost)
    {
        lock (usageLock)
        {
            calls++;
            inputTokens += input;
            outputTokens += output;
            cost += callCost ?? 0;
            costUnknown |= callCost == null;
        }
    }

    // One call with a structured output: the answer can only hold the values the schema allows
    public static async Task<JsonNode> Classify(Config config, string prompt, string input, JsonObject properties)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. properties.Select(x => JsonValue.Create(x.Key))]),
            ["additionalProperties"] = false,
        };
        var promptPath = Path.Combine(Run.Dir, "prompts", prompt);
        if (Run.ClaudeCli)
            return await ClassifyWithCli(config, promptPath, input, schema);

        var client = new AnthropicClient();
        var response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = config.Model,
            MaxTokens = 16000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = File.ReadAllText(promptPath),
            OutputConfig = new BetaOutputConfig
            {
                Effort = config.Effort,
                Format = new BetaJsonOutputFormat { Schema = schema.ToDictionary(x => x.Key, x => JsonSerializer.SerializeToElement(x.Value)) },
            },
            Messages = [new() { Role = Role.User, Content = input }],
        });
        AddUsage(response.Usage.InputTokens, response.Usage.OutputTokens,
            Prices.TryGetValue(config.Model, out var price) ? (response.Usage.InputTokens * price.Input + response.Usage.OutputTokens * price.Output) / 1_000_000m : null);
        if (response.StopReason != "end_turn")
            throw new InvalidOperationException($"Claude stopped with `{response.StopReason}`.");
        var text = string.Concat(response.Content.Select(x => x.Value).OfType<BetaTextBlock>().Select(x => x.Text));
        return JsonNode.Parse(text) ?? throw new InvalidOperationException("Claude returned no JSON.");
    }

    // Local runs: the same prompt and schema through `claude -p`, so they use the Claude Code login (a subscription
    // for example) instead of an API key. No tools, no CLAUDE.md, skills or hooks: the input is all it sees.
    static async Task<JsonNode> ClassifyWithCli(Config config, string promptPath, string input, JsonObject schema)
    {
        var start = new ProcessStartInfo("claude") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in (string[])["-p", "--safe-mode", "--tools", "", "--no-session-persistence", "--output-format", "json",
            "--json-schema", schema.ToJsonString(), "--system-prompt-file", promptPath, "--model", config.Model, "--effort", config.Effort])
            start.ArgumentList.Add(arg);
        start.Environment.Remove("ANTHROPIC_API_KEY");
        using var process = Process.Start(start)!;
        // The input can be larger than a command line: it goes through stdin
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var result = JsonNode.Parse(await output is { Length: > 0 } text ? text : "{}");
        // The CLI gives the cost of the call itself; it caches its prompts, so most input tokens are cache tokens
        if (result?["usage"] is JsonNode usage)
        {
            var allInput = ((long?)usage["input_tokens"] ?? 0) + ((long?)usage["cache_creation_input_tokens"] ?? 0) + ((long?)usage["cache_read_input_tokens"] ?? 0);
            AddUsage(allInput, (long?)usage["output_tokens"] ?? 0, (decimal?)result["total_cost_usd"]);
        }
        if (process.ExitCode != 0 || (bool?)result?["is_error"] == true || result?["structured_output"] is not JsonNode answer)
            throw new InvalidOperationException($"claude failed ({process.ExitCode}): {(string?)result?["subtype"]} {(string?)result?["result"]} {(await error).Trim()}");
        return answer.DeepClone();
    }
}

sealed class Config
{
    public required string Model, Effort;
    public required int MaxDiffChars, StaleDays, NoReviewerDays, ConflictNudgeHours, ConflictNudgeMinDays;
    public required double AreaShare;
    public required bool NudgeReviewers, NudgeAuthors, NudgeConflicts, Digest;
    public required string DigestMentionTeam;
    public required HashSet<string> ReviewerAssociations, ReviewerBots, NoNudgeAuthors, PrTypes, IssueTypes, Platforms, SuiteLabels, CompanionAreas, ClaudeOnlyAreas;
    public required Dictionary<string, LabelSpec> StatusLabels, OtherLabels;
    public required List<(Regex Pattern, string? Area)> Areas;
    // Areas no path shows (the plugin system is spread over several folders) are Claude's choice only
    public IEnumerable<string> AreaLabels => Areas.Select(x => x.Area).OfType<string>().Concat(ClaudeOnlyAreas).Distinct();

    public static Config Load(string path)
    {
        var json = JsonNode.Parse(File.ReadAllText(path), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip })!;
        static HashSet<string> Set(JsonNode? node) => [.. node!.AsArray().Select(x => (string)x!)];
        static Dictionary<string, LabelSpec> Labels(JsonNode? node) => node!.AsObject().ToDictionary(x => x.Key, x => new LabelSpec((string)x.Value!["color"]!, (string)x.Value!["description"]!));
        return new Config
        {
            Model = (string)json["model"]!,
            Effort = (string)json["effort"]!,
            MaxDiffChars = (int)json["maxDiffChars"]!,
            StaleDays = (int)json["staleDays"]!,
            NoReviewerDays = (int)json["noReviewerDays"]!,
            AreaShare = (double)json["areaShare"]!,
            NudgeReviewers = (bool)json["nudgeReviewers"]!,
            NudgeAuthors = (bool)json["nudgeAuthors"]!,
            NudgeConflicts = (bool)json["nudgeConflicts"]!,
            ConflictNudgeHours = (int)json["conflictNudgeHours"]!,
            ConflictNudgeMinDays = (int)json["conflictNudgeMinDays"]!,
            Digest = (bool)json["digest"]!,
            DigestMentionTeam = (string)json["digestMentionTeam"]!,
            ReviewerAssociations = Set(json["reviewerAssociations"]),
            ReviewerBots = Set(json["reviewerBots"]),
            NoNudgeAuthors = Set(json["noNudgeAuthors"]),
            PrTypes = Set(json["prTypes"]),
            IssueTypes = Set(json["issueTypes"]),
            Platforms = Set(json["platforms"]),
            SuiteLabels = Set(json["suiteLabels"]),
            CompanionAreas = Set(json["companionAreas"]),
            ClaudeOnlyAreas = Set(json["claudeOnlyAreas"]),
            StatusLabels = Labels(json["statusLabels"]),
            OtherLabels = Labels(json["otherLabels"]),
            Areas = [.. json["areas"]!.AsArray().Select(x => (new Regex((string)x![0]!, RegexOptions.IgnoreCase), (string?)x[1]))],
        };
    }
}

record LabelSpec(string Color, string Description);
// Commit: the commit the review was made on (GitHub.ReviewedCommit), null when not known
record Review(string Author, string Association, string State, DateTimeOffset At, bool Bot, string? Commit, string Body);
record LabelEvent(string Label, string By, DateTimeOffset At);
record Comment(string Author, DateTimeOffset At, string Body);
record PrFile(string Path, string? PreviousPath, string Status, int Additions, int Deletions, string? Patch);
record IssueInfo(int Number, string Title, string Body, string Author, bool AuthorIsBot, string Association, List<string> Labels, List<Comment> Comments, DateTimeOffset CreatedAt);
record SearchResult(int Number, string State, string Title, string Body);

sealed record Pr(
    int Number, string Title, string Body, string Author, bool AuthorIsBot, string AuthorAssociation, string Base, string Head, bool IsDraft, string Mergeable,
    string? ReviewDecision, string? Ci, bool CiNeedsApproval, List<string> Labels, List<string> Assignees, List<string> ReviewRequests, List<string> TeamReviewRequests,
    List<Review> Reviews, List<Comment> Comments, List<Comment> BotComments, List<LabelEvent> LabelEvents, Dictionary<string, DateTimeOffset> LabelAdded,
    HashSet<string> LabelsRemoved, DateTimeOffset CreatedAt, DateTimeOffset ReadyAt, DateTimeOffset LastPush, DateTimeOffset? LastForcePush)
{
    // Pushes, comments and review thread replies of the author (a reply in a review thread is a review on GitHub)
    public DateTimeOffset LastAuthorActivity => Max(LastPush, CreatedAt,
        Comments.Where(x => x.Author == Author).Select(x => x.At), Reviews.Where(x => x.Author == Author).Select(x => x.At));

    public DateTimeOffset LastHumanActivity => Max(LastPush, ReadyAt, Comments.Select(x => x.At), Reviews.Select(x => x.At));

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b, params IEnumerable<DateTimeOffset>[] more)
        => more.SelectMany(x => x).Append(a).Append(b).Max();
}

sealed class GitHub
{
    const string PrFields = """
        number title body baseRefName headRefOid isDraft createdAt mergeable reviewDecision authorAssociation
        author { login __typename }
        labels(first: 50) { nodes { name } }
        assignees(first: 10) { nodes { login } }
        reviewRequests(first: 20) { nodes { requestedReviewer { __typename ... on User { login } ... on Team { slug } } } }
        commits(last: 1) { nodes { commit { committedDate statusCheckRollup { state } checkSuites(first: 40, filterBy: { appId: 15368 }) { nodes { conclusion } } } } }
        reviews(last: 50) { nodes { submittedAt state body authorAssociation author { login __typename } commit { oid committedDate } } }
        timelineItems(last: 100, itemTypes: [ISSUE_COMMENT, HEAD_REF_FORCE_PUSHED_EVENT, PULL_REQUEST_COMMIT, READY_FOR_REVIEW_EVENT]) {
          nodes {
            __typename
            ... on IssueComment { createdAt body author { login __typename } }
            ... on HeadRefForcePushedEvent { createdAt beforeCommit { oid committedDate } afterCommit { oid } }
            ... on PullRequestCommit { commit { committedDate } }
            ... on ReadyForReviewEvent { createdAt }
          }
        }
        labelEvents: timelineItems(last: 20, itemTypes: [LABELED_EVENT]) {
          nodes { ... on LabeledEvent { createdAt label { name } actor { login __typename } } }
        }
        unlabelEvents: timelineItems(last: 20, itemTypes: [UNLABELED_EVENT]) {
          nodes { ... on UnlabeledEvent { label { name } } }
        }
        """;

    readonly string owner, name;
    // Labels set with the workflow's GITHUB_TOKEN start no workflow. The CI suite labels must start PR Label Suites,
    // so they are set with SUITE_LABELS_TOKEN (the Stride Bot app's) when there is one.
    readonly HttpClient http, suiteHttp;

    public string Repo => $"{owner}/{name}";

    // False in GitHub Actions without SUITE_LABELS_TOKEN. Local runs use the gh login, a person's token.
    public bool StartsWorkflows { get; }

    public GitHub(string repo)
    {
        (owner, name) = (repo.Split('/')[0], repo.Split('/')[1]);
        http = Client(Environment.GetEnvironmentVariable("GH_TOKEN") ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? GhAuthToken());
        var suiteToken = Environment.GetEnvironmentVariable("SUITE_LABELS_TOKEN");
        suiteHttp = suiteToken is { Length: > 0 } ? Client(suiteToken) : http;
        StartsWorkflows = suiteToken is { Length: > 0 } || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true";
    }

    static HttpClient Client(string token)
    {
        var client = new HttpClient { BaseAddress = new Uri("https://api.github.com/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("stride-triage");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    // Local runs use the gh CLI login
    static string GhAuthToken()
    {
        using var process = Process.Start(new ProcessStartInfo("gh", "auth token") { RedirectStandardOutput = true })!;
        var token = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return token.Length > 0 ? token : throw new InvalidOperationException("No GH_TOKEN, and `gh auth token` returned nothing.");
    }

    public async Task<Pr?> PullRequest(int number)
    {
        var data = await GraphQL($"query($owner: String!, $name: String!, $number: Int!) {{ repository(owner: $owner, name: $name) {{ pullRequest(number: $number) {{ {PrFields} }} }} }}",
            new { owner, name, number });
        return data["repository"]?["pullRequest"] is { } node ? ParsePr(node) : null;
    }

    public async Task<List<Pr>> OpenPullRequests()
    {
        var result = new List<Pr>();
        string? after = null;
        do
        {
            var data = await GraphQL($"query($owner: String!, $name: String!, $after: String) {{ repository(owner: $owner, name: $name) {{ pullRequests(states: OPEN, first: 20, after: $after) {{ pageInfo {{ hasNextPage endCursor }} nodes {{ {PrFields} }} }} }} }}",
                new { owner, name, after });
            var page = data["repository"]!["pullRequests"]!;
            result.AddRange(page["nodes"]!.AsArray().Select(x => ParsePr(x!)));
            after = page["pageInfo"]!["hasNextPage"]!.GetValue<bool>() ? (string?)page["pageInfo"]!["endCursor"] : null;
        }
        while (after != null);
        return result;
    }

    record ForcePush(DateTimeOffset At, string? Before, DateTimeOffset? BeforeAt, string? After);

    // The commit a review was made on. GitHub can move a review to a commit that a later force push made (#3757: an
    // approval at 01:55 shown on the commit pushed at 01:58). Such a review covers the head before the first force push
    // after it, if that head was already committed at review time; null when that is not known.
    static string? ReviewedCommit(JsonNode review, List<ForcePush> forcePushes)
    {
        var at = Date(review["submittedAt"]);
        var oid = (string?)review["commit"]?["oid"];
        var pushed = forcePushes.Where(x => x.At >= at).ToList();
        if (oid is null || pushed.Count == 0 || !(review["commit"]!["committedDate"] is { } committed && Date(committed) > at || pushed.Any(x => x.After == oid)))
            return oid;
        return pushed[0] is { Before: { } before, BeforeAt: { } beforeAt } && beforeAt <= at ? before : null;
    }

    static Pr ParsePr(JsonNode node)
    {
        var author = (string?)node["author"]?["login"] ?? "ghost";
        var commit = node["commits"]?["nodes"]?.AsArray().FirstOrDefault()?["commit"];
        var items = node["timelineItems"]!["nodes"]!.AsArray().OfType<JsonNode>().ToList();
        var comments = new List<Comment>();
        var botComments = new List<Comment>();
        var createdAt = Date(node["createdAt"]);
        var readyAt = createdAt;
        DateTimeOffset? lastForcePush = null;
        var lastPush = commit?["committedDate"] is { } committed ? Date(committed) : createdAt;
        var forcePushes = items.Where(x => (string?)x["__typename"] == "HeadRefForcePushedEvent")
            .Select(x => new ForcePush(Date(x["createdAt"]), (string?)x["beforeCommit"]?["oid"], x["beforeCommit"]?["committedDate"] is { } at ? Date(at) : null, (string?)x["afterCommit"]?["oid"]))
            .OrderBy(x => x.At).ToList();
        // From the reviews, not the timeline: the timeline leaves out the reviews that only reply in a review thread
        var reviews = node["reviews"]!["nodes"]!.AsArray().OfType<JsonNode>().Where(x => x["submittedAt"] != null)
            .Select(x => new Review((string?)x["author"]?["login"] ?? "ghost", (string?)x["authorAssociation"] ?? "NONE", (string)x["state"]!, Date(x["submittedAt"]),
                IsBot(x["author"]), ReviewedCommit(x, forcePushes), (string?)x["body"] ?? ""))
            .ToList();
        foreach (var item in items)
        {
            switch ((string?)item["__typename"])
            {
                case "IssueComment":
                    var comment = new Comment((string?)item["author"]?["login"] ?? "ghost", Date(item["createdAt"]), (string?)item["body"] ?? "");
                    (IsBot(item["author"]) ? botComments : comments).Add(comment);
                    break;
                case "HeadRefForcePushedEvent":
                    lastPush = Max(lastPush, Date(item["createdAt"]));
                    lastForcePush = Date(item["createdAt"]);
                    break;
                case "PullRequestCommit":
                    lastPush = Max(lastPush, Date(item["commit"]!["committedDate"]));
                    break;
                case "ReadyForReviewEvent":
                    readyAt = Max(readyAt, Date(item["createdAt"]));
                    break;
            }
        }
        var labeled = node["labelEvents"]!["nodes"]!.AsArray().OfType<JsonNode>().Where(x => x["label"] != null).ToList();
        // Labels people set (the workflow's own changes are by a bot)
        var labelEvents = labeled.Where(x => !IsBot(x["actor"]))
            .Select(x => new LabelEvent((string)x["label"]!["name"]!, (string?)x["actor"]?["login"] ?? "ghost", Date(x["createdAt"]))).ToList();
        var labelAdded = labeled.GroupBy(x => (string)x["label"]!["name"]!).ToDictionary(x => x.Key, x => x.Max(y => Date(y["createdAt"])));
        var requested = node["reviewRequests"]!["nodes"]!.AsArray().Select(x => x!["requestedReviewer"]).OfType<JsonNode>().ToList();
        return new Pr(
            Number: (int)node["number"]!,
            Title: (string)node["title"]!,
            Body: (string?)node["body"] ?? "",
            Author: author,
            AuthorIsBot: IsBot(node["author"]),
            AuthorAssociation: (string?)node["authorAssociation"] ?? "NONE",
            Base: (string)node["baseRefName"]!,
            Head: (string)node["headRefOid"]!,
            IsDraft: (bool)node["isDraft"]!,
            Mergeable: (string)node["mergeable"]!,
            ReviewDecision: (string?)node["reviewDecision"],
            Ci: (string?)commit?["statusCheckRollup"]?["state"],
            // The rollup ignores fork PR workflow runs that wait for a maintainer's approval
            CiNeedsApproval: commit?["checkSuites"]?["nodes"]?.AsArray().Any(x => (string?)x?["conclusion"] == "ACTION_REQUIRED") == true,
            Labels: [.. node["labels"]!["nodes"]!.AsArray().Select(x => (string)x!["name"]!)],
            Assignees: [.. node["assignees"]!["nodes"]!.AsArray().Select(x => (string)x!["login"]!)],
            ReviewRequests: [.. requested.Where(x => (string?)x["__typename"] == "User").Select(x => (string)x["login"]!)],
            TeamReviewRequests: [.. requested.Where(x => (string?)x["__typename"] == "Team").Select(x => (string)x["slug"]!)],
            Reviews: reviews, Comments: comments, BotComments: botComments, LabelEvents: labelEvents, LabelAdded: labelAdded,
            LabelsRemoved: [.. node["unlabelEvents"]!["nodes"]!.AsArray().Select(x => (string?)x?["label"]?["name"]).OfType<string>()],
            CreatedAt: createdAt, ReadyAt: readyAt, LastPush: lastPush, LastForcePush: lastForcePush);
    }

    public async Task<List<PrFile>> PullRequestFiles(int number)
    {
        var result = new List<PrFile>();
        for (var page = 1; page <= 30; page++)
        {
            var files = (await Rest(HttpMethod.Get, $"repos/{owner}/{name}/pulls/{number}/files?per_page=100&page={page}"))!.AsArray();
            result.AddRange(files.Select(x => new PrFile((string)x!["filename"]!, (string?)x["previous_filename"], (string)x["status"]!, (int)x["additions"]!, (int)x["deletions"]!, (string?)x["patch"])));
            if (files.Count < 100)
                break;
        }
        return result;
    }

    // The PR's commits at `head` are the ones at `reviewed`, rebased: same commit messages in the same order, and the same
    // added and removed lines in all (context lines and line numbers change with the base). About 5 calls, as status runs
    // every 10 minutes.
    public async Task<bool> SameCommits(int number, string reviewed, string head)
    {
        const int maxCommits = 20;
        var data = (await GraphQL("""
            query($owner: String!, $name: String!, $number: Int!, $reviewed: GitObjectID!) { repository(owner: $owner, name: $name) {
              pullRequest(number: $number) {
                headRefOid baseRefOid baseRefName
                commits(first: 21) { totalCount nodes { commit { message parents(first: 2) { nodes { oid } } } } }
                timelineItems(last: 50, itemTypes: [BASE_REF_FORCE_PUSHED_EVENT]) { nodes { ... on BaseRefForcePushedEvent { beforeCommit { oid } } } }
              }
              reviewed: object(oid: $reviewed) { ... on Commit { history(first: 21) { nodes { oid message parents { totalCount } } } } }
            } }
            """, new { owner, name, number, reviewed }))["repository"]!;
        var pr = data["pullRequest"]!;
        var current = pr["commits"]!["nodes"]!.AsArray().Select(x => x!["commit"]!).ToList();
        var old = data["reviewed"]?["history"]?["nodes"]?.AsArray().OfType<JsonNode>().ToList() ?? [];
        if ((string)pr["headRefOid"]! != head || (int)pr["commits"]!["totalCount"]! > maxCommits || old.Count <= current.Count
            || current.Any(x => x["parents"]!["nodes"]!.AsArray().Count != 1) || old.Take(current.Count).Any(x => (int)x["parents"]!["totalCount"]! != 1)
            || !old.Take(current.Count).Reverse().Select(x => (string)x["message"]!).SequenceEqual(current.Select(x => (string)x["message"]!)))
            return false;

        var oldBase = (string)old[current.Count]["oid"]!;
        var newBase = (string)current[0]["parents"]!["nodes"]![0]!["oid"]!;
        if (Changes(await Rest(HttpMethod.Get, $"repos/{owner}/{name}/compare/{oldBase}...{reviewed}")) is not { } before
            || Changes(await Rest(HttpMethod.Get, $"repos/{owner}/{name}/compare/{newBase}...{head}")) != before)
            return false;

        // A commit dropped from the start would be left below the old commits: what is below must be in the base branch,
        // now or before one of its force pushes (a PR stack rebases the base branch too)
        var tips = pr["timelineItems"]!["nodes"]!.AsArray().Select(x => (string?)x?["beforeCommit"]?["oid"]).OfType<string>().Prepend((string)pr["baseRefOid"]!).ToList();
        foreach (var tip in tips.Distinct())
        {
            if (await Contains(tip, oldBase))
                return true;
        }
        // In a PR stack the base branch is the head of the PR below, and GitHub does not always add its force pushes to
        // this PR's timeline (both pushed at once): that PR's own timeline has them
        foreach (var tip in (await StackHeads((string)pr["baseRefName"]!)).Except(tips))
        {
            if (await Contains(tip, oldBase))
                return true;
        }
        // The PR below can be rebased and merged in the same push (#3757 on 11-10): GitHub then moves this PR to the next
        // base and records no event. What was below is then a PR merged into the base branch.
        foreach (var below in (await Rest(HttpMethod.Get, $"repos/{owner}/{name}/commits/{oldBase}/pulls"))!.AsArray())
        {
            if ((string?)below?["merge_commit_sha"] is { } merge && below["merged_at"] != null && await Contains((string)pr["baseRefOid"]!, merge))
                return true;
        }
        return false;
    }

    async Task<bool> Contains(string tip, string commit) =>
        (int)(await Rest(HttpMethod.Get, $"repos/{owner}/{name}/compare/{commit}...{tip}"))!["behind_by"]! == 0;

    // The heads before each force push of the open PR whose head is this branch of the repo
    async Task<List<string>> StackHeads(string branch)
    {
        var prs = (await GraphQL("""
            query($owner: String!, $name: String!, $branch: String!) { repository(owner: $owner, name: $name) {
              pullRequests(headRefName: $branch, states: OPEN, first: 5) { nodes {
                headRepository { nameWithOwner }
                timelineItems(last: 50, itemTypes: [HEAD_REF_FORCE_PUSHED_EVENT]) { nodes { ... on HeadRefForcePushedEvent { beforeCommit { oid } } } }
              } }
            } }
            """, new { owner, name, branch }))["repository"]!["pullRequests"]!["nodes"]!.AsArray();
        return prs.Where(x => string.Equals((string?)x?["headRepository"]?["nameWithOwner"], $"{owner}/{name}", StringComparison.OrdinalIgnoreCase))
            .SelectMany(x => x!["timelineItems"]!["nodes"]!.AsArray().Select(e => (string?)e?["beforeCommit"]?["oid"]).OfType<string>())
            .Distinct().ToList();
    }

    // The added and removed lines of a compare; null when GitHub cuts its file list
    static string? Changes(JsonNode? compare)
    {
        var files = compare?["files"]?.AsArray().OfType<JsonNode>().ToList();
        if (files is null || files.Count >= 300)
            return null;
        return string.Join("\n", files.OrderBy(x => (string)x["filename"]!, StringComparer.Ordinal).Select(x =>
            $"{x["status"]} {x["previous_filename"]} {x["filename"]}\n" + ((string?)x["patch"] is { } patch
                ? string.Join("\n", patch.Split('\n').Where(line => line.StartsWith('+') || line.StartsWith('-')))
                // Binary or too large: the file's content must be the same
                : $"blob {x["sha"]}")));
    }

    // GitHub refuses the diff of a very large PR: the patches of the file list are the fallback
    public async Task<string> PullRequestDiff(int number, List<PrFile> files)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"repos/{owner}/{name}/pulls/{number}");
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("application/vnd.github.diff");
        using var response = await http.SendAsync(request);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadAsStringAsync();
        return string.Join("\n", files.Select(x => $"--- {x.Path}\n{x.Patch ?? "(no patch: binary or too large)"}"));
    }

    public async Task<IssueInfo?> Issue(int number)
    {
        var data = await GraphQL("""
            query($owner: String!, $name: String!, $number: Int!) {
              repository(owner: $owner, name: $name) {
                issue(number: $number) {
                  number title body createdAt authorAssociation
                  author { login __typename }
                  labels(first: 50) { nodes { name } }
                  comments(last: 50) { nodes { createdAt body author { login __typename } } }
                }
              }
            }
            """, new { owner, name, number });
        return data["repository"]?["issue"] is { } node ? ParseIssue(node) : null;
    }

    // Without their comments: the backfill only labels, from the issue text
    public async Task<List<IssueInfo>> OpenIssues()
    {
        var result = new List<IssueInfo>();
        string? after = null;
        do
        {
            var data = await GraphQL("""
                query($owner: String!, $name: String!, $after: String) {
                  repository(owner: $owner, name: $name) {
                    issues(states: OPEN, first: 50, after: $after) {
                      pageInfo { hasNextPage endCursor }
                      nodes { number title body createdAt authorAssociation author { login __typename } labels(first: 50) { nodes { name } } }
                    }
                  }
                }
                """, new { owner, name, after });
            var page = data["repository"]!["issues"]!;
            result.AddRange(page["nodes"]!.AsArray().Select(x => ParseIssue(x!)));
            after = page["pageInfo"]!["hasNextPage"]!.GetValue<bool>() ? (string?)page["pageInfo"]!["endCursor"] : null;
        }
        while (after != null);
        return result;
    }

    static IssueInfo ParseIssue(JsonNode node) => new(
        (int)node["number"]!, (string)node["title"]!, (string?)node["body"] ?? "",
        (string?)node["author"]?["login"] ?? "ghost", IsBot(node["author"]), (string?)node["authorAssociation"] ?? "NONE",
        [.. node["labels"]!["nodes"]!.AsArray().Select(x => (string)x!["name"]!)],
        [.. (node["comments"]?["nodes"]?.AsArray() ?? []).Select(x => new Comment((string?)x!["author"]?["login"] ?? "ghost", Date(x["createdAt"]), (string?)x["body"] ?? ""))],
        Date(node["createdAt"]));

    // Works for PRs too: on GitHub's REST API a PR is an issue
    public async Task<(bool Open, List<string> Labels)> IssueLabels(int number)
    {
        var issue = (await Rest(HttpMethod.Get, $"repos/{owner}/{name}/issues/{number}"))!;
        return ((string?)issue["state"] == "open", [.. issue["labels"]!.AsArray().Select(x => (string)x!["name"]!)]);
    }

    // A few searches from the title words: GitHub search requires every word, so one search with all of them finds little
    public async Task<List<SearchResult>> SearchIssues(int exclude, string title)
    {
        var words = Regex.Matches(title.ToLowerInvariant(), @"[a-z0-9][a-z0-9._#+-]{2,}").Select(x => x.Value)
            .Where(x => !StopWords.Contains(x)).Distinct().OrderByDescending(x => x.Length).Take(4).ToList();
        var queries = new List<string>();
        if (words.Count >= 3) queries.Add(string.Join(" ", words.Take(3)));
        if (words.Count >= 2) queries.Add(string.Join(" ", words.Take(2)));
        queries.AddRange(words.Take(2));

        var result = new Dictionary<int, SearchResult>();
        foreach (var query in queries.Distinct())
        {
            var data = await Rest(HttpMethod.Get, $"search/issues?per_page=8&q={Uri.EscapeDataString($"repo:{owner}/{name} is:issue {query}")}");
            foreach (var item in data!["items"]!.AsArray())
            {
                var number = (int)item!["number"]!;
                if (number != exclude)
                    result.TryAdd(number, new SearchResult(number, (string)item["state"]!, (string)item["title"]!, (string?)item["body"] ?? ""));
            }
            if (result.Count >= 15)
                break;
        }
        return [.. result.Values.Take(15)];
    }

    static readonly HashSet<string> StopWords = ["the", "and", "for", "not", "with", "when", "from", "does", "doesn't", "can't", "cannot", "after", "into", "that", "this", "are", "using", "use", "stride", "issue", "bug", "error", "feature", "request", "support", "add", "should", "would", "could", "have", "has", "been", "but", "all", "any", "its", "work", "working", "works"];

    public async Task<(int Number, string Body)?> DigestIssue()
    {
        var data = await Rest(HttpMethod.Get, $"repos/{owner}/{name}/issues?labels=triage-digest&state=open&per_page=5");
        return data!.AsArray().FirstOrDefault() is { } issue ? ((int)issue["number"]!, (string?)issue["body"] ?? "") : null;
    }

    public async Task<HashSet<string>> Labels()
    {
        var result = new HashSet<string>();
        for (var page = 1; ; page++)
        {
            var labels = (await Rest(HttpMethod.Get, $"repos/{owner}/{name}/labels?per_page=100&page={page}"))!.AsArray();
            result.UnionWith(labels.Select(x => (string)x!["name"]!));
            if (labels.Count < 100)
                return result;
        }
    }

    public Task CreateLabel(string label, string color, string description) => Rest(HttpMethod.Post, $"repos/{owner}/{name}/labels", new { name = label, color, description });
    public Task AddLabels(int number, List<string> labels, bool startsWorkflows = false) =>
        Rest(HttpMethod.Post, $"repos/{owner}/{name}/issues/{number}/labels", new { labels }, startsWorkflows ? suiteHttp : http);
    public Task RemoveLabel(int number, string label) => Rest(HttpMethod.Delete, $"repos/{owner}/{name}/issues/{number}/labels/{Uri.EscapeDataString(label)}");
    public Task Comment(int number, string body) => Rest(HttpMethod.Post, $"repos/{owner}/{name}/issues/{number}/comments", new { body });

    // The text of a file of the repo on a branch, null when it isn't there
    public async Task<string?> FileText(string path, string branch)
    {
        try
        {
            var file = await Rest(HttpMethod.Get, $"repos/{owner}/{name}/contents/{path}?ref={Uri.EscapeDataString(branch)}");
            return (string?)file?["content"] is { } content ? Encoding.UTF8.GetString(Convert.FromBase64String(content.Replace("\n", ""))) : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }
    public Task CreateIssue(string title, string body, List<string> labels) => Rest(HttpMethod.Post, $"repos/{owner}/{name}/issues", new { title, body, labels });
    public Task UpdateIssueBody(int number, string body) => Rest(HttpMethod.Patch, $"repos/{owner}/{name}/issues/{number}", new { body });

    async Task<JsonNode> GraphQL(string query, object variables)
    {
        var result = (await Rest(HttpMethod.Post, "graphql", new { query, variables }))!;
        if (result["errors"] is JsonArray { Count: > 0 } errors)
            throw new InvalidOperationException($"GraphQL: {errors.ToJsonString()}");
        return result["data"]!;
    }

    async Task<JsonNode?> Rest(HttpMethod method, string path, object? body = null, HttpClient? client = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body != null)
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await (client ?? http).SendAsync(request);
            // Rate limited (the search API allows 30 calls a minute): wait for the reset, then try again
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests && attempt < 3
                && response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.First() == "0"
                && response.Headers.TryGetValues("x-ratelimit-reset", out var reset))
            {
                var wait = DateTimeOffset.FromUnixTimeSeconds(long.Parse(reset.First())) - DateTimeOffset.UtcNow;
                if (wait < TimeSpan.FromMinutes(2))
                {
                    await Task.Delay(wait > TimeSpan.Zero ? wait + TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(1));
                    continue;
                }
            }
            return await Read(method, path, response);
        }
    }

    static async Task<JsonNode?> Read(HttpMethod method, string path, HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        // Removing a label the issue does not have is not an error for us
        if (method == HttpMethod.Delete && response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length > 0 ? JsonNode.Parse(text) : null;
    }

    static bool IsBot(JsonNode? author) => (string?)author?["__typename"] == "Bot" || ((string?)author?["login"])?.EndsWith("[bot]", StringComparison.Ordinal) == true;
    static DateTimeOffset Date(JsonNode? node) => DateTimeOffset.Parse((string)node!);
    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
