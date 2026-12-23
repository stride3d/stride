# Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
# Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

<#
.SYNOPSIS
    Comments "Released in Stride X.Y.Z" on the issues that an engine release fixes, once a maintainer reviewed the messages.
.DESCRIPTION
    list         Finds the issues fixed in -From..-Tag and what to do on each. Changes nothing on GitHub: it writes
                 issues.json, review.md and summary.md in -Folder. Runs from a full clone.
    open-review  Adds review.md as a section of the review issue, for a maintainer to edit.
    post         Posts what that section says now, then removes it. Runs once the run is approved. An issue without a
                 milestone also gets the one named X.Y, if there is one.

    The review issue is one closed issue for all releases, as an edit of its text notifies nobody. It has a section per
    release in review, which belongs to one run of the workflow.

    Our comment on an issue carries a hidden marker with the tag of its release, so that no issue gets it twice, and so that
    the comment of a beta is edited when a stable version has the fix.
#>
param(
    [Parameter(Mandatory, Position = 0)][ValidateSet('list', 'open-review', 'post')][string]$Command,
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$Tag,
    [string]$From,
    [string]$Folder = 'released-issues',
    [Parameter(Mandatory)][long]$RunId,
    [int]$ReviewIssue,
    [int]$SecondsBetweenComments = 2
)

$ErrorActionPreference = 'Stop'
$environment = 'release-comments'
$bot = 'github-actions[bot]'
$reviewTitle = 'Release comments to review'
$maybeHeading = '### Maybe fixed'

if ($Tag -notmatch '^releases/((\d+\.\d+)\.\d+(?:\.\d+)?(-[0-9A-Za-z.]+)?)$') {
    Write-Output "::error::'$Tag' is not the tag of an engine release, such as releases/4.5.13."
    exit 1
}
$version, $majorMinor, $isStable = $Matches[1], $Matches[2], (-not $Matches[3])
$owner, $name = $Repository.Split('/')
$issuesFile = Join-Path $Folder 'issues.json'
$reviewFile = Join-Path $Folder 'review.md'
$summaryFile = Join-Path $Folder 'summary.md'
$runUrl = "https://github.com/$Repository/actions/runs/$RunId"

function Invoke-Native {
    $arguments = $args[1..($args.Count - 1)]
    $output = & $args[0] @arguments
    if ($LASTEXITCODE -ne 0) { throw "$($args[0]) $($arguments[0..1] -join ' ') failed with exit code $LASTEXITCODE" }
    $output
}

# The output of gh for each list of arguments, by key, a few calls at a time.
function Invoke-GhCalls([Collections.IDictionary]$calls) {
    $outputs = @{}
    $calls.GetEnumerator() | ForEach-Object -ThrottleLimit 6 -Parallel {
        $arguments = $_.Value
        $output = gh @arguments 2>$null
        @{ Key = $_.Key; Output = "$output"; ExitCode = $LASTEXITCODE }
    } | ForEach-Object { $outputs[$_.Key] = $_ }
    $outputs
}

# What the repository has for each key, whose GraphQL field $toField gives. A number or a commit that GitHub doesn't know has none.
function Get-RepositoryFields([object[]]$keys, [scriptblock]$toField) {
    $calls = [ordered]@{}
    for ($i = 0; $i -lt $keys.Count; $i += 40) {
        $fields = $keys[$i..([Math]::Min($i + 40, $keys.Count) - 1)].ForEach({ "k$($_): $(& $toField $_)" })
        $calls["$i"] = @('api', 'graphql', '-f', "query=query { repository(owner: `"$owner`", name: `"$name`") { $fields } }")
    }
    $values = @{}
    foreach ($call in (Invoke-GhCalls $calls).Values) {
        $result = $call.Output | ConvertFrom-Json
        # gh fails for an unknown number too
        $failures = @(foreach ($e in $result.errors) { if ($e.type -ne 'NOT_FOUND') { $e.message } })
        if ($failures -or -not $result.data.repository) { throw "A GraphQL query failed: $failures $($result.message)" }
        foreach ($property in $result.data.repository.PSObject.Properties) { $values[$property.Name.Substring(1)] = $property.Value }
    }
    $values
}

function Format-Commit([string]$sha) { "[$($sha.Substring(0, [Math]::Min(10, $sha.Length)))](https://github.com/$Repository/commit/$sha)" }

# The issues that a pull request names without saying whether it fixes them: in its title, or alone under "Related Issue".
function Get-NamedIssues($pullRequest, [string]$reference) {
    $text = $pullRequest.title
    if ($pullRequest.body -replace '(?s)<!--.*?-->' -match '(?ms)^#+[ \t]*Related Issues?[ \t]*\r?$(.*?)(?=^#+\s|\z)') {
        $related = $Matches[1]
        # Any other word can mean that it is not a fix, such as "Part of"
        if (-not ($related -replace $reference -replace '(?i)\band\b|[\s,;.*-]')) { $text += " $related" }
    }
    [regex]::Matches($text, $reference).ForEach({ [int]$_.Groups[1].Value })
}

function Get-Title([string]$message) { $message.Split("`n")[0].Trim() }

# The pull requests of which a backport left commits out. $picked has the titles of the picked commits of each.
function Get-PartlyPicked([hashtable]$picked) {
    $found = Get-RepositoryFields @($picked.Keys) { "pullRequest(number: $($args[0])) { commits(first: 100) { nodes { commit { message parents { totalCount } } } } }" }
    foreach ($number in $picked.Keys) {
        # A squash or a merge commit has the whole pull request, and its number in the title
        if ($picked[$number] -match "#$number\b") { continue }
        $commits = $found["$number"].commits.nodes.commit.Where({ $_.parents.totalCount -lt 2 })
        if ($commits.Where({ $picked[$number] -notcontains (Get-Title $_.message) })) { $number }
    }
}

# The issues that the commits of a range fix, by number: those their pull requests close, and those a commit message closes.
# Maybe is set on those that are not certain: a pull request or the title of a commit only names them, or Partly is set, as
# the range has only some commits of the pull request.
# A backport counts as the commit it was picked from, as only that one leads to the pull request.
function Get-FixedIssues([string]$range) {
    $sources = [ordered]@{}
    $messages = @{}
    foreach ($entry in ((Invoke-Native git log -z '--format=%H%n%B' $range) -join "`n").Split("`0", [StringSplitOptions]::RemoveEmptyEntries)) {
        $sha, $message = $entry.Trim().Split("`n", 2)
        $sources[$sha] = @([regex]::Matches($message, '(?i)\b(?:cherry[- ]picked|ported) from commit ([0-9a-f]{7,40})\b').ForEach({ $_.Groups[1].Value }))
        $messages[$sha] = $message
    }

    $shas = @(@($sources.Keys) + @($sources.Values.ForEach({ $_ })) | Select-Object -Unique)
    $commits = Get-RepositoryFields $shas {
        "object(expression: `"$($args[0])`") { ... on Commit { message associatedPullRequests(first: 10) { nodes {
            number title body merged repository { nameWithOwner }
            closingIssuesReferences(first: 50) { nodes { number title state stateReason repository { nameWithOwner } } } } } } }"
    }

    $issues = @{}
    $closedByMessage = @{}
    $named = @{}
    $picked = @{}
    $reference = "(?:$([regex]::Escape($Repository))#|(?<![\w/&#])#|https://github\.com/$([regex]::Escape($Repository))/issues/)(\d{1,9})\b"
    $closes = "(?i)\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?):?\s+$reference"
    foreach ($sha in $sources.Keys) {
        $origins = @($sources[$sha].Where({ $commits[$_] }))
        if (-not $origins) { $origins = @($sha) }
        foreach ($text in @($messages[$sha]) + $origins.ForEach({ $commits[$_].message })) {
            foreach ($match in [regex]::Matches("$text", $closes)) { $closedByMessage[[int]$match.Groups[1].Value] = $origins[0] }
            foreach ($match in [regex]::Matches((Get-Title $text), $reference)) { $named[[int]$match.Groups[1].Value] ??= @{ By = Format-Commit $origins[0] } }
        }
        foreach ($origin in $origins) {
            foreach ($pullRequest in $commits[$origin].associatedPullRequests.nodes) {
                if (-not $pullRequest.merged -or $pullRequest.repository.nameWithOwner -ne $Repository) { continue }
                $pullNumber = [int]$pullRequest.number
                $closing = $pullRequest.closingIssuesReferences.nodes.Where({ $_.repository.nameWithOwner -eq $Repository })
                $namedHere = @(Get-NamedIssues $pullRequest $reference)
                if (-not $closing -and -not $namedHere) { continue }
                if ($origin -ne $sha) { $picked[$pullNumber] = @($picked[$pullNumber]) + (Get-Title $commits[$origin].message) }

                $link = "[#$pullNumber](https://github.com/$Repository/pull/$pullNumber)"
                foreach ($number in $namedHere) { $named[$number] = @{ By = $link; PullRequest = $pullNumber } }
                foreach ($issue in $closing) {
                    $issues[[int]$issue.number] ??= @{ Issue = $issue; PullRequests = @{} }
                    $issues[[int]$issue.number].PullRequests[$pullNumber] = $link
                }
            }
        }
    }

    $partly = @(Get-PartlyPicked $picked)
    foreach ($number in @($issues.Keys)) {
        $entry = $issues[$number]
        $entry.By = @($entry.PullRequests.Keys | Sort-Object).ForEach({ $entry.PullRequests[$_] + $(if ($partly -contains $_) { ', in part' }) })
        $entry.Partly = -not $closedByMessage[$number] -and -not $entry.PullRequests.Keys.Where({ $partly -notcontains $_ })
        $entry.Maybe = $entry.Partly
    }

    $numbers = @(@($closedByMessage.Keys) + @($named.Keys) | Select-Object -Unique).Where({ -not $issues.ContainsKey($_) })
    $found = Get-RepositoryFields $numbers { "issueOrPullRequest(number: $($args[0])) { ... on Issue { number title state stateReason } }" }
    foreach ($number in $numbers) {
        # A pull request gives an object without a number
        if (-not $found["$number"].number) { continue }
        $sha = $closedByMessage[$number]
        $issues[$number] = @{ Issue = $found["$number"]; By = @($sha ? (Format-Commit $sha) : "named by $($named[$number].By)"); Maybe = -not $sha }
        $issues[$number].Partly = -not $sha -and $partly -contains $named[$number].PullRequest
    }
    $issues
}

# Our comment on each issue that has one, by number: its id, and the version it names. The marker counts only in a comment of
# the bot, as anyone can write it.
function Get-OurComments([int[]]$numbers) {
    $calls = [ordered]@{}
    foreach ($number in $numbers) { $calls["$number"] = @('api', '--paginate', '--slurp', "repos/$Repository/issues/$number/comments?per_page=100") }
    $comments = @{}
    foreach ($call in (Invoke-GhCalls $calls).Values) {
        if ($call.ExitCode -ne 0) { throw "Could not read the comments of issue $($call.Key): $($call.Output)" }
        foreach ($page in $call.Output | ConvertFrom-Json) {
            foreach ($comment in $page) {
                if ($comment.user.login -eq $bot -and $comment.body -match '<!-- stride-released: releases/(\S+) -->') {
                    $comments[[int]$call.Key] = @{ Id = $comment.id; Version = $Matches[1] }
                }
            }
        }
    }
    $comments
}

# post, edit or none. A stable version that has the fix replaces a beta, also one of a later X.Y (a backport).
function Get-Action($ourComment) {
    if (-not $ourComment) { 'post' }
    elseif ($isStable -and $ourComment.Version.Contains('-')) { 'edit' }
    else { 'none' }
}

function Format-Cell([string]$text) { $text -replace '([\\|<>\[\]`*_])', '\$1' }

# The title is a link too, as GitHub acts on a #123 or an @name in plain text.
function Format-IssueTable($issues, [string]$by = 'Fixed by') {
    "| Issue | Title | $by |"
    '|---|---|---|'
    foreach ($entry in $issues) {
        $url = "https://github.com/$Repository/issues/$($entry.Issue.number)"
        "| [#$($entry.Issue.number)]($url) | [$(Format-Cell $entry.Issue.title)]($url)$(if ($entry.Maybe -and $entry.Issue.state -eq 'OPEN') { ' (still open)' }) | $($entry.By -join ', ') |"
    }
}

# The same table for the review issue: a link through this address doesn't show on the issue it leads to.
function Format-ReviewTable($issues, [string]$by = 'Fixed by') {
    (Format-IssueTable $issues $by).Replace('https://github.com/', 'https://redirect.github.com/')
}

function Add-IssueTable([Collections.Generic.List[string]]$lines, $issues, [string]$heading, [string]$by = 'Fixed by') {
    $lines.AddRange([string[]]@("### $heading", '', (Format-IssueTable $issues $by), '').ForEach({ $_ }))
}

function Invoke-List {
    if (-not $From) { throw 'list needs -From, the previous release.' }
    # This API gives published releases only
    $release = Invoke-Native gh api "repos/$Repository/releases/tags/$Tag" | ConvertFrom-Json

    $fixed = Get-FixedIssues "$From..$Tag"
    # The previous release can be on its own branch: what only that branch has was picked from this one, and is released already.
    $before = Get-FixedIssues "$Tag..$From"
    $new = @()
    $maybe = @()
    $already = 0
    foreach ($entry in $fixed.Values | Sort-Object { $_.Issue.number }) {
        $other = $before[[int]$entry.Issue.number]
        if ($other.Partly) {
            $entry.By = @($entry.By) + "in part in ``$From``"
            $entry.Maybe = $true
        } elseif ($other -and ($entry.Maybe -or -not $other.Maybe)) {
            if (-not $entry.Maybe) { $already++ }
            continue
        }
        if (-not $entry.Maybe) { $new += $entry }
        elseif ($entry.Issue.state -eq 'OPEN' -or $entry.Issue.stateReason -eq 'COMPLETED') { $maybe += $entry }
    }
    $open = @($new.Where({ $_.Issue.state -eq 'OPEN' }))
    $completed = @($new.Where({ $_.Issue.state -eq 'CLOSED' -and $_.Issue.stateReason -eq 'COMPLETED' }))
    $ourComments = Get-OurComments ($completed + $maybe).ForEach({ $_.Issue.number })
    foreach ($entry in $completed + $maybe) { $entry.Action = Get-Action $ourComments[[int]$entry.Issue.number] }
    $todo = @($completed.Where({ $_.Action -ne 'none' }))
    $maybe = @($maybe.Where({ $_.Action -ne 'none' }))

    $link = "[$version]($($release.html_url))"
    if ($isStable) {
        $message = "Released in Stride $link."
    } else {
        $hasStable = @(Invoke-Native git tag --list "releases/$majorMinor.*").Where({ $_ -notmatch '-' }).Count -gt 0
        $message = "Available in the beta $link. It will be in the $($hasStable ? 'next ' : '')stable $majorMinor release."
    }

    [void](New-Item -ItemType Directory -Force $Folder)
    ConvertTo-Json @(($todo + $maybe).ForEach({ @{ number = $_.Issue.number; action = $_.Action } })) | Set-Content $issuesFile

    @(
        "## Stride $version"
        ''
        "For the issues that Stride $version fixes. [The run]($runUrl) posts these comments once it is approved."
        ''
        '```'
        $todo.ForEach({ "$($_.Issue.number) | $($_.Action) | $message" })
        '```'
        if ($todo) {
            ''
            Format-ReviewTable $todo
        }
        if ($maybe) {
            ''
            $maybeHeading
            ''
            'These get nothing as they are. Either a pull request or a commit names them, without saying that it fixes them, or only some commits of the pull request are in the release. To post one, move its line to the block above. An issue that is still open stays open: close it yourself.'
            ''
            '```'
            $maybe.ForEach({ "$($_.Issue.number) | $($_.Action) | $message" })
            '```'
            ''
            Format-ReviewTable $maybe 'Why'
        }
    ) | Set-Content $reviewFile

    $lines = [Collections.Generic.List[string]]::new()
    $lines.AddRange([string[]]@("## Issues fixed in Stride $version", '',
        "From ``$From`` to ``$Tag``: $($completed.Count) issues completed, $($todo.Count) to comment on. $already more were already fixed in ``$From``.", ''))
    $post = @($todo.Where({ $_.Action -eq 'post' }))
    $edit = @($todo.Where({ $_.Action -eq 'edit' }))
    if ($post) { Add-IssueTable $lines $post "New comment ($($post.Count))" }
    if ($edit) { Add-IssueTable $lines $edit "Our comment about a beta, to edit ($($edit.Count))" }
    if ($open) { Add-IssueTable $lines $open "Still open, no comment ($($open.Count)): close them if they are fixed" }
    if ($maybe) { Add-IssueTable $lines $maybe "Maybe fixed ($($maybe.Count)): no comment, unless you move them in the review" 'Why' }
    $lines | Set-Content $summaryFile
    Write-Output "$($completed.Count) issues completed, $($post.Count) to post, $($edit.Count) to edit, $($open.Count) still open, $($maybe.Count) maybe fixed, $already already fixed in $From."
}

# The sections of the review issue: the tag, the run and the text of each.
function Get-Sections([string]$body) {
    $body = $body.Replace("`r`n", "`n")
    $sections = @([regex]::Matches($body, '(?s)<!-- review (releases/\S+) run (\d+) -->\n(.*?)\n<!-- end review -->').ForEach({
        @{ Tag = $_.Groups[1].Value; RunId = [long]$_.Groups[2].Value; Text = $_.Groups[3].Value }
    }))
    if ([regex]::Matches($body, '<!-- (end )?review ').Count -ne 2 * $sections.Count) {
        throw 'A hidden <!-- review --> line of the review issue was changed or deleted: put it back from the edit history of the issue.'
    }
    $sections
}

function Set-Sections([int]$number, $sections) {
    $body = @(
        "The comments that [Release: Comment on Fixed Issues](https://github.com/$Repository/actions/workflows/released-issues.yml) is about to post on the issues that a release fixes. This issue stays closed, and each release uses it again."
        ''
        '- **Change a message:** edit the text after `post |` or `edit |`. Keep it on one line.'
        '- **Leave an issue out:** delete its line.'
        '- `post` adds a comment. `edit` changes our comment about a beta, which notifies nobody.'
        ''
        'Then approve the run of the release. To post nothing, reject it. An issue without a milestone also gets the one of the release, such as `4.5`, if it exists.'
        ''
        if ($sections) { $sections.ForEach({ "<!-- review $($_.Tag) run $($_.RunId) -->`n$($_.Text)`n<!-- end review -->`n" }) } else { '**Nothing to review now.**' }
    ) -join "`n"
    Invoke-Native gh api --silent -X PATCH "repos/$Repository/issues/$number" -f "body=$body"
}

# The review issue, which the first run makes. It is closed and locked before it has any text, so that only its creation notifies.
function Get-ReviewIssue {
    $pages = Invoke-Native gh api --paginate --slurp "repos/$Repository/issues?creator=$([Uri]::EscapeDataString($bot))&state=all&per_page=100" | ConvertFrom-Json
    foreach ($page in $pages) {
        foreach ($issue in $page) {
            if ($issue.title -eq $reviewTitle -and -not $issue.pull_request) { return $issue }
        }
    }
    $issue = Invoke-Native gh api -X POST "repos/$Repository/issues" -f "title=$reviewTitle" | ConvertFrom-Json
    Invoke-Native gh api --silent -X PATCH "repos/$Repository/issues/$($issue.number)" -f state=closed -f state_reason=not_planned
    Invoke-Native gh api --silent -X PUT "repos/$Repository/issues/$($issue.number)/lock"
    $issue
}

# Whether the run of a section can no longer post it: it was rejected, failed or deleted, or is an earlier attempt of this one.
function Test-RunEnded([long]$id) {
    if ($id -eq $RunId) { return $true }
    $run = gh api "repos/$Repository/actions/runs/$id" 2>$null | ConvertFrom-Json
    if ($run.status -notin 'completed', '404' -and -not $run.id) { throw "Could not read the run $id`: $($run.message)" }
    $run.status -in 'completed', '404'
}

function Invoke-OpenReview {
    if (@(Get-Content $issuesFile -Raw | ConvertFrom-Json).Count -eq 0) {
        Write-Output "::notice::No issue to comment on for Stride $version."
        return
    }

    # GitHub makes a missing environment by itself, without a reviewer: the comments would go out at once.
    $settings = gh api "repos/$Repository/environments/$environment" 2>$null | ConvertFrom-Json
    if (-not $settings.protection_rules.Where({ $_.type -eq 'required_reviewers' -and $_.reviewers })) {
        Write-Output "::error::The environment '$environment' has no required reviewer, or does not exist: add one in Settings > Environments."
        exit 1
    }

    $issue = Get-ReviewIssue
    $sections = @((Get-Sections $issue.body).Where({ -not (Test-RunEnded $_.RunId) }))
    if ($sections.Tag -contains $Tag) {
        $other = $sections.Where({ $_.Tag -eq $Tag })[0].RunId
        Write-Output "::error::The comments of Stride $version are already in review, in $($issue.html_url). Approve or reject their run first: https://github.com/$Repository/actions/runs/$other"
        exit 1
    }
    Set-Sections $issue.number ($sections + @{ Tag = $Tag; RunId = $RunId; Text = (Get-Content $reviewFile -Raw).Replace("`r`n", "`n").Trim() })

    "review-issue=$($issue.number)" >> $env:GITHUB_OUTPUT
    "**[Review the comments]($($issue.html_url))**, then approve this run (**Review deployments**)." >> $env:GITHUB_STEP_SUMMARY
    Write-Output "::notice::Review the comments in $($issue.html_url), then approve this run."
}

# The lines of the code block of a section, without the part about the issues that are maybe fixed. Stops at the first one that is not as expected.
function Read-Section([string]$text, $listed) {
    $lines = $text.Split("`n")
    $end = [array]::IndexOf($lines.ForEach({ $_.Trim() }), $maybeHeading)
    if ($end -ge 0) { $lines = @($lines | Select-Object -First $end) }
    $fences = @(for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match '^\s*```') { $i } })
    if ($fences.Count -ne 2) { throw "The section of Stride $version must have one code block with the comments, above '$maybeHeading'." }
    $seen = @{}
    for ($i = $fences[0] + 1; $i -lt $fences[1]; $i++) {
        if (-not $lines[$i].Trim()) { continue }
        if ($lines[$i] -notmatch '^\s*(\d{1,9})\s*\|\s*(post|edit)\s*\|\s*(\S.*?)\s*$') { throw "This line can't be read: $($lines[$i])" }
        $entry = @{ Number = [int]$Matches[1]; Action = $Matches[2]; Message = $Matches[3] }
        if ($listed.number -notcontains $entry.Number) { throw "Issue $($entry.Number) is not one that the run listed." }
        if ($seen[$entry.Number]) { throw "Issue $($entry.Number) is there twice." }
        $seen[$entry.Number] = $true
        $entry
    }
}

# Gives the milestone of the release to an issue that has none. Returns what the summary says about it.
function Set-Milestone([int]$number, [string]$current, $milestone) {
    if ($current) { return "$(Format-Cell $current), as before" }
    if (-not $milestone) { return 'none' }
    try {
        Invoke-Native gh api --silent -X PATCH "repos/$Repository/issues/$number" -F "milestone=$($milestone.number)"
        $milestone.title
    } catch {
        Write-Host "::warning::No milestone on issue $number`: $_"
        'failed'
    }
}

function Invoke-Post {
    $isOurs = { $_.Tag -eq $Tag -and $_.RunId -eq $RunId }
    $section = (Get-Sections (Invoke-Native gh api "repos/$Repository/issues/$ReviewIssue" | ConvertFrom-Json).body).Where($isOurs)
    if (-not $section) { throw "The review issue no longer has the section of this run. Run the workflow again for $Tag." }
    $comments = @(Read-Section $section[0].Text @(Get-Content $issuesFile -Raw | ConvertFrom-Json))

    # A patch release can come after its milestone was closed
    $milestone = (Invoke-Native gh api --paginate --slurp "repos/$Repository/milestones?state=all&per_page=100" | ConvertFrom-Json).ForEach({ $_ }).Where({ $_.title -eq $majorMinor })[0]
    $issues = if ($comments) { Get-RepositoryFields $comments.Number { "issue(number: $($args[0])) { milestone { title } }" } }

    $results = [Collections.Generic.List[string]]::new()
    foreach ($entry in $comments) {
        $body = "$($entry.Message)`n`n<!-- stride-released: $Tag -->"
        $result = $null
        try {
            $ourComment = (Get-OurComments $entry.Number)[$entry.Number]
            $action = Get-Action $ourComment
            if ($action -ne $entry.Action) {
                # Such as a comment that an earlier try of this job posted
                $result = 'skipped: our comment changed since the list'
            } elseif ($action -eq 'post') {
                Invoke-Native gh api --silent -X POST "repos/$Repository/issues/$($entry.Number)/comments" -f "body=$body"
                $result = 'posted'
            } else {
                Invoke-Native gh api --silent -X PATCH "repos/$Repository/issues/comments/$($ourComment.Id)" -f "body=$body"
                $result = 'edited'
            }
        } catch {
            # A locked issue, for example: the others still get their comment
            $result = 'failed'
            Write-Output "::warning::No comment on issue $($entry.Number): $_"
        }
        $milestoneResult = Set-Milestone $entry.Number $issues["$($entry.Number)"].milestone.title $milestone
        Write-Output "$($entry.Number): $result, milestone: $milestoneResult"
        $results.Add("| [#$($entry.Number)](https://github.com/$Repository/issues/$($entry.Number)) | $result | $milestoneResult | $($entry.Message.Replace('|', '\|')) |")
        Start-Sleep -Seconds $SecondsBetweenComments
    }

    @("## Comments for Stride $version", '', $(if (-not $milestone) { "There is no milestone ``$majorMinor``, so none was set.", '' }), '| Issue | Comment | Milestone | Message |', '|---|---|---|---|') + $results >> $env:GITHUB_STEP_SUMMARY

    # Read again, as another release may have added its section meanwhile
    $sections = @((Get-Sections (Invoke-Native gh api "repos/$Repository/issues/$ReviewIssue" | ConvertFrom-Json).body).Where({ -not (& $isOurs) }))
    Set-Sections $ReviewIssue $sections
}

try {
    switch ($Command) {
        'list' { Invoke-List }
        'open-review' { Invoke-OpenReview }
        'post' { Invoke-Post }
    }
} catch {
    Write-Output "::error::$_"
    exit 1
}
