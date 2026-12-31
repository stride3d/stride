# Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
# Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

<#
.SYNOPSIS
    Comments "Released in Stride X.Y.Z" on the issues that an engine release fixes, once a maintainer reviewed the messages.
.DESCRIPTION
    list         Finds the issues fixed in -From..-Tag and what to do on each. Changes nothing on GitHub: it writes
                 issues.json, review.md and summary.md in -Folder. Runs from a full clone. When the release has only a part
                 of a fix, Claude writes what is in and what is not, through the claude CLI and its key or login.
    open-review  Adds review.md as a section of the review issue, where a maintainer ticks the issues to comment on.
    post         Comments on the issues ticked in that section, then removes it. Runs once the run is approved. An issue
                 without a milestone also gets the one named X.Y, if there is one.

    The review issue is one closed issue for all releases, as an edit of its text notifies nobody. It has a section per
    release in review, which belongs to one run of the workflow.

    Our comment on an issue names the first release of each X.Y that has the fix, such as 4.4.5 and 4.5.12-beta: a later
    release edits it. A stable release takes the place of the beta of its X.Y. The comment carries a hidden marker with the
    tags of these releases, so that no issue gets it twice. The marker also says when the comment is only about a part of the
    fix: the release with the rest then gets a comment of its own.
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
# The one of .github/triage/config.json
$model = 'claude-opus-5-6'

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

# The titles of the commits that a branch has as backports.
function Get-BackportedTitles([string]$branch) {
    $bodies = Invoke-Native git log -i -E '--grep=(cherry[- ]picked|ported) from commit [0-9a-f]{40}' '--format=%B' $branch
    $shas = [Collections.Generic.HashSet[string]]::new([string[]][regex]::Matches($bodies -join "`n", '(?i)\b(?:cherry[- ]picked|ported) from commit ([0-9a-f]{40})\b').ForEach({ $_.Groups[1].Value }))
    foreach ($line in Invoke-Native git log --all '--format=%H %s') {
        if ($shas.Contains($line.Substring(0, 40))) { $line.Substring(41).Trim() }
    }
}

# The pull requests of which a branch has only some commits, by number: how many commits they have, and those that are missing.
# $picked has the commits of the range that were picked from each.
function Get-PartialPicks([hashtable]$picked, [string]$branch) {
    $partial = @{}
    if (-not $picked.Count) { return $partial }
    $backported = @(Get-BackportedTitles $branch)
    $found = Get-RepositoryFields @($picked.Keys) { "pullRequest(number: $($args[0])) { commits(first: 100) { nodes { commit { oid message parents { totalCount } } } } }" }
    foreach ($number in $picked.Keys) {
        # A squash or a merge commit has the whole pull request, and its number in the title
        if ($picked[$number].Title -match "#$number\b") { continue }
        $commits = $found["$number"].commits.nodes.commit.Where({ $_.parents.totalCount -lt 2 })
        $missing = @($commits.Where({ (@($picked[$number].Title) + $backported) -notcontains (Get-Title $_.message) }))
        if ($missing) { $partial[$number] = @{ Total = $commits.Count; Missing = $missing; Picked = $picked[$number] } }
    }
    $partial
}

# The issues that the commits of a range fix, by number: those their pull requests close, and those a commit message closes.
# Maybe is set on those that are not certain: a pull request or the title of a commit only names them, or Partly has the pull
# requests of which the end of the range has only some commits.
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
                if ($origin -ne $sha) { $picked[$pullNumber] = @($picked[$pullNumber]).Where({ $_ }) + @{ Title = Get-Title $commits[$origin].message; Sha = $sha } }

                $link = "[#$pullNumber](https://github.com/$Repository/pull/$pullNumber)"
                foreach ($number in $namedHere) { $named[$number] = @{ By = $link; PullRequest = $pullNumber } }
                foreach ($issue in $closing) {
                    $issues[[int]$issue.number] ??= @{ Issue = $issue; PullRequests = @{} }
                    $issues[[int]$issue.number].PullRequests[$pullNumber] = $link
                }
            }
        }
    }

    $partial = Get-PartialPicks $picked ($range -split '\.\.')[1]
    $count = { if ($partial[$args[0]]) { ", $($partial[$args[0]].Total - $partial[$args[0]].Missing.Count) of $($partial[$args[0]].Total) commits" } }
    foreach ($number in @($issues.Keys)) {
        $entry = $issues[$number]
        $entry.By = @($entry.PullRequests.Keys | Sort-Object).ForEach({ $entry.PullRequests[$_] + (& $count $_) })
        $entry.Partly = if (-not $closedByMessage[$number] -and -not $entry.PullRequests.Keys.Where({ -not $partial[$_] })) { $entry.PullRequests.Keys.ForEach({ @{ Number = $_; Commits = $partial[$_] } }) }
        $entry.Maybe = [bool]$entry.Partly
    }

    $numbers = @(@($closedByMessage.Keys) + @($named.Keys) | Select-Object -Unique).Where({ -not $issues.ContainsKey($_) })
    $found = Get-RepositoryFields $numbers { "issueOrPullRequest(number: $($args[0])) { ... on Issue { number title state stateReason } }" }
    foreach ($number in $numbers) {
        # A pull request gives an object without a number
        if (-not $found["$number"].number) { continue }
        $sha = $closedByMessage[$number]
        $pullNumber = $named[$number].PullRequest
        $issues[$number] = @{ Issue = $found["$number"]; By = @($sha ? (Format-Commit $sha) : "named by $($named[$number].By)$(if ($pullNumber) { & $count $pullNumber })"); Maybe = -not $sha; Named = -not $sha }
        $issues[$number].Partly = if (-not $sha -and $pullNumber -and $partial[$pullNumber]) { @{ Number = $pullNumber; Commits = $partial[$pullNumber] } }
    }
    $issues
}

# Our last comment on each issue that has one, by number: its id, the versions it names, and whether it is only about a part of
# the fix. The marker counts only in a comment of the bot, as anyone can write it.
function Get-OurComments([int[]]$numbers) {
    $calls = [ordered]@{}
    foreach ($number in $numbers) { $calls["$number"] = @('api', '--paginate', '--slurp', "repos/$Repository/issues/$number/comments?per_page=100") }
    $comments = @{}
    foreach ($call in (Invoke-GhCalls $calls).Values) {
        if ($call.ExitCode -ne 0) { throw "Could not read the comments of issue $($call.Key): $($call.Output)" }
        foreach ($page in $call.Output | ConvertFrom-Json) {
            foreach ($comment in $page) {
                if ($comment.user.login -eq $bot -and $comment.body -match '<!-- stride-released: (releases/\S+(?: releases/\S+)*)( in part)? -->') {
                    $comments[[int]$call.Key] = @{ Id = $comment.id; Versions = $Matches[1].Replace('releases/', '').Split(' '); Part = [bool]$Matches[2] }
                }
            }
        }
    }
    $comments
}

# Whether our comment names a beta of the X.Y of this release, which is stable.
function Test-ReplacesBeta($ourComment) { $isStable -and $ourComment.Versions -like "$majorMinor.*-*" }

# post, edit or none.
function Get-Action($ourComment) {
    if (-not $ourComment) { 'post' }
    elseif ($ourComment.Versions -contains $version) { 'none' }
    elseif ($ourComment.Part) { 'post' }
    elseif ($ourComment.Versions -like "$majorMinor.*") { (Test-ReplacesBeta $ourComment) ? 'edit' : 'none' }
    # After a beta, the betas of a later X.Y have the fix too: naming them says nothing new
    elseif ($isStable -or $ourComment.Versions -notlike '*-*') { 'edit' }
    else { 'none' }
}

# The versions that our comment names once it is edited for this release, the lowest first.
function Get-EditedVersions($ourComment) {
    @($ourComment.Versions -notlike "$majorMinor.*") + $version | Sort-Object { [version]($_ -replace '-.*') }
}

# The message of a comment that names several versions, at least one of them stable.
function Format-Versions([string[]]$versions) {
    $join = {
        $links = @($args[0].ForEach({ "[$_](https://github.com/$Repository/releases/tag/releases/$_)" }))
        $links.Count -gt 1 ? "$($links[0..($links.Count - 2)] -join ', ') and $($links[-1])" : $links[0]
    }
    $betas = @($versions -like '*-*')
    "Released in Stride $(& $join @($versions -notlike '*-*'))$(if ($betas) { " and in the beta$($betas.Count -gt 1 ? 's' : '') $(& $join $betas)" })."
}

# One line of Markdown for a text of others, which keeps its code in backticks. An invisible space goes into a #123, an @name
# or an address, as GitHub would link it, and tell that issue or that person.
function Format-Text([string]$text) {
    [regex]::Replace(($text -replace '\s+', ' ').Trim(), '(`[^`]+`)|([\\<>\[\]`*_])|(?:[@#](?=\w)|\bGH-(?=\d)|:(?=//))', {
        param($match)
        if ($match.Groups[1].Success) { $match.Value } elseif ($match.Groups[2].Success) { "\$($match.Value)" } else { "$($match.Value)&#8203;" }
    })
}

function Format-IssueTable($issues, [string]$by = 'Fixed by') {
    "| Issue | Title | $by |"
    '|---|---|---|'
    foreach ($entry in $issues) {
        $url = "https://github.com/$Repository/issues/$($entry.Issue.number)"
        "| [#$($entry.Issue.number)]($url) | $((Format-Text $entry.Issue.title).Replace('|', '\|'))$(if ($entry.Maybe -and $entry.Issue.state -eq 'OPEN') { ' (still open)' }) | $($entry.By -join ', ') |"
    }
}

# The checkbox of an issue in the review, and the points of its comment when the release has only a part of the fix.
function Format-ReviewItem($entry) {
    $url = "https://github.com/$Repository/issues/$($entry.Issue.number)"
    $notes = @(
        $entry.Maybe ? $entry.By : "fixed $($entry.NotYet ? 'in part ' : '')by $($entry.By -join ', ')"
        if ($entry.Others) { "the others only change $($entry.Others)" }
        if ($entry.Maybe -and $entry.Issue.state -eq 'OPEN') { 'still open' }
        if ($entry.Action -eq 'edit' -and -not $entry.NotYet) { "edits our comment about $($entry.OurComment.Versions -join ' and ')" }
    ).ForEach({ $_ })
    $line = "- [$($entry.Maybe ? ' ' : 'x')] [#$($entry.Issue.number)]($url) $(Format-Text $entry.Issue.title) ($($notes -join ', '))"
    # A link through this address doesn't show on the issue it leads to
    $line.Replace('https://github.com/', 'https://redirect.github.com/')
    if ($entry.Action -eq 'edit' -and -not $entry.NotYet) {
        $versions = @(Get-EditedVersions $entry.OurComment)
        if ($versions.Count -gt 1) { "  - Message: $(Format-Versions $versions)" }
    }
    if ($entry.Fixed) { $entry.Fixed.ForEach({ "  - Fixed: $_" }) }
    if ($entry.NotYet) { $entry.NotYet.ForEach({ "  - Not yet: $_" }) }
}

# Sets, for each issue whose fix is only in part in the release, what it fixes and what is missing (Fixed, NotYet), as Claude
# puts it for those who follow the issue. When nothing that matters to them is missing, sets what the missing commits change
# (Others) instead. Known is set when Claude answered: without it, the points are the titles of the commits.
function Add-Points($entries) {
    $numbers = @($entries.ForEach({ $_.Issue.number; $_.Partly.Number }) | Select-Object -Unique)
    $texts = Get-RepositoryFields $numbers { "issueOrPullRequest(number: $($args[0])) { ... on Issue { title body } ... on PullRequest { title body } }" }
    $calls = @{}
    foreach ($part in $entries.Partly) {
        foreach ($sha in @($part.Commits.Picked.Sha) + @($part.Commits.Missing.oid)) { $calls[$sha] = @('api', "repos/$Repository/commits/$sha") }
    }
    $commits = Invoke-GhCalls $calls
    $describe = {
        $commit = $commits[$args[0]].Output | ConvertFrom-Json
        if (-not $commit.sha) { throw "Could not read the commit $($args[0]): $($commit.message)" }
        '<commit>', $commit.commit.message
        foreach ($file in $commit.files) {
            $patch = "$($file.patch)"
            "--- $($file.filename) ($($file.status))", ($patch.Length -gt 20000 ? "$($patch.Substring(0, 20000))`n[the rest of this file is cut]" : $patch)
        }
        '</commit>'
    }
    $inputs = @{}
    foreach ($entry in $entries) {
        $inputs[[int]$entry.Issue.number] = @(
            '<issue>', $texts["$($entry.Issue.number)"].title, '', $texts["$($entry.Issue.number)"].body, '</issue>'
            foreach ($part in $entry.Partly) {
                '<pull_request>', $texts["$($part.Number)"].title, '', $texts["$($part.Number)"].body, '</pull_request>'
                '<commits_in_the_release>', $part.Commits.Picked.Sha.ForEach({ & $describe $_ }), '</commits_in_the_release>'
                '<commits_not_in_the_release>', $part.Commits.Missing.oid.ForEach({ & $describe $_ }), '</commits_not_in_the_release>'
            }
        ).ForEach({ $_ }) -join "`n"
    }

    $points = @{ type = 'array'; items = @{ type = 'string' } }
    $schema = ConvertTo-Json -Compress -Depth 5 ([ordered]@{
        type = 'object'
        properties = [ordered]@{ complete = @{ type = 'boolean' }; others = @{ type = 'string' }; fixed = $points; not_yet = $points }
        required = @('complete', 'others', 'fixed', 'not_yet')
        additionalProperties = $false
    })
    $prompt = Join-Path $PSScriptRoot 'released-issues-prompt.md'
    $answers = @{}
    if (Get-Command claude -ErrorAction Ignore) {
        # The texts of the issues come from anyone: no tools, and only the fields of the schema
        $inputs.GetEnumerator() | ForEach-Object -ThrottleLimit 4 -Parallel {
            $output = $_.Value | claude -p --safe-mode --tools '' --no-session-persistence --output-format json --json-schema $using:schema --system-prompt-file $using:prompt --model $using:model --effort high 2>$null
            @{ Number = $_.Key; Output = "$output" }
        } | ForEach-Object { $answers[$_.Number] = try { $_.Output | ConvertFrom-Json } catch { } }
    }

    foreach ($entry in $entries) {
        $result = $answers[[int]$entry.Issue.number]
        $answer = $result.structured_output
        $entry.Known = $answer -and -not $result.is_error
        if ($entry.Known) {
            if ($answer.complete) { $entry.Others = Format-Text $answer.others }
            else { $entry.Fixed, $entry.NotYet = @($answer.fixed.ForEach({ Format-Text $_ })), @($answer.not_yet.ForEach({ Format-Text $_ })) }
        } else {
            Write-Host "::warning::Claude wrote nothing for issue $($entry.Issue.number) ($($result.subtype) $($result.result)): the review has the titles of the commits."
            $entry.Fixed = @($entry.Partly.ForEach({ $_.Commits.Picked.Title }) | Select-Object -Unique | ForEach-Object { Format-Text $_ })
            $entry.NotYet = @($entry.Partly.ForEach({ $_.Commits.Missing.message }) | ForEach-Object { Format-Text (Get-Title $_) } | Select-Object -Unique)
        }
    }
    $cost = ($answers.Values.total_cost_usd | Measure-Object -Sum).Sum
    Write-Host "Claude: $($answers.Count) calls, `$$([Math]::Round($cost, 2))."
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
    foreach ($entry in $fixed.Values) {
        $other = $before[[int]$entry.Issue.number]
        if ($other.Partly) { $entry.By = @($entry.By) + "in part in ``$From``" }
        $entry.Before = $other -and -not $other.Partly -and ($entry.Maybe -or -not $other.Maybe)
    }
    $releasedBefore = @($fixed.Values.Where({ $_.Before }))
    # The first stable release of an X.Y still takes the place of its betas in our comments
    $ourComments = if ($isStable -and $releasedBefore) { Get-OurComments $releasedBefore.ForEach({ $_.Issue.number }) } else { @{} }
    $new = @()
    $maybe = @()
    $already = 0
    foreach ($entry in $fixed.Values | Sort-Object { $_.Issue.number }) {
        if ($entry.Before -and -not (Test-ReplacesBeta $ourComments[[int]$entry.Issue.number])) {
            if (-not $entry.Maybe) { $already++ }
            continue
        }
        if (-not $entry.Maybe) { $new += $entry }
        elseif ($entry.Issue.state -eq 'OPEN' -or $entry.Issue.stateReason -eq 'COMPLETED') { $maybe += $entry }
    }
    $open = @($new.Where({ $_.Issue.state -eq 'OPEN' }))
    $completed = @($new.Where({ $_.Issue.state -eq 'CLOSED' -and $_.Issue.stateReason -eq 'COMPLETED' }))
    $ourComments = Get-OurComments ($completed + $maybe).ForEach({ $_.Issue.number })
    foreach ($entry in $completed + $maybe) {
        $entry.OurComment = $ourComments[[int]$entry.Issue.number]
        $entry.Action = Get-Action $entry.OurComment
    }
    $todo = @($completed.Where({ $_.Action -ne 'none' }))
    $maybe = @($maybe.Where({ $_.Action -ne 'none' }))

    $partly = @($maybe.Where({ $_.Partly }))
    if ($partly) {
        Add-Points $partly
        $sure = @($partly.Where({ $_.Known -and ($_.Fixed -or -not $_.NotYet) -and -not $_.Named -and $_.Issue.state -eq 'CLOSED' }))
        foreach ($entry in $sure) { $entry.Maybe = $false }
        $completed += $sure
        # The partial fixes first, as their texts need a check
        $todo = @($todo + $sure | Sort-Object { -not $_.NotYet }, { $_.Issue.number })
        $maybe = @($maybe.Where({ $_.Maybe }))
    }
    $partial = @($todo.Where({ $_.NotYet }))

    $link = "[$version]($($release.html_url))"
    if ($isStable) {
        $message = "Released in Stride $link."
        $partMessage = "Part of the fix is released in Stride ${link}:"
    } else {
        $hasStable = @(Invoke-Native git tag --list "releases/$majorMinor.*").Where({ $_ -notmatch '-' }).Count -gt 0
        $message = "Available in the beta $link. It will be in the $($hasStable ? 'next ' : '')stable $majorMinor release."
        $partMessage = "Part of the fix is available in the beta ${link}:"
    }

    [void](New-Item -ItemType Directory -Force $Folder)
    ConvertTo-Json @(($todo + $maybe).ForEach({ @{ number = $_.Issue.number; action = $_.Action; versions = "$($_.OurComment.Versions)" } })) | Set-Content $issuesFile

    # Read-Section takes no other kind of line
    @(
        "## Stride $version ([run]($runUrl))"
        ''
        "**Message:** $message"
        if ($partial -or $maybe) {
            ''
            "**Message for a part:** $partMessage"
        }
        if ($todo) {
            ''
            '### Fixed'
            ''
            $todo.ForEach({ Format-ReviewItem $_ })
        }
        if ($maybe) {
            ''
            '### Maybe fixed'
            ''
            $maybe.ForEach({ Format-ReviewItem $_ })
        }
    ) | Set-Content $reviewFile

    $lines = [Collections.Generic.List[string]]::new()
    $lines.AddRange([string[]]@("## Issues fixed in Stride $version", '',
        "From ``$From`` to ``$Tag``: $($completed.Count) issues completed, $($todo.Count) to comment on. $already more were already fixed in ``$From``.", ''))
    $post = @($todo.Where({ $_.Action -eq 'post' }))
    $edit = @($todo.Where({ $_.Action -eq 'edit' }))
    if ($post) { Add-IssueTable $lines $post "New comment ($($post.Count))" }
    if ($edit) { Add-IssueTable $lines $edit "Our comment about another version, to edit ($($edit.Count))" }
    if ($open) { Add-IssueTable $lines $open "Still open, no comment ($($open.Count)): close them if they are fixed" }
    if ($maybe) { Add-IssueTable $lines $maybe "Maybe fixed ($($maybe.Count)): no comment, unless you tick them in the review" 'Why' }
    $lines | Set-Content $summaryFile
    Write-Output "$($completed.Count) issues completed ($($partial.Count) in part), $($post.Count) to post, $($edit.Count) to edit, $($open.Count) still open, $($maybe.Count) maybe fixed, $already already fixed in $From."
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
        '- **Choose the issues:** each ticked issue gets the message of its release.'
        '- **Fixed in part:** the points under an issue, `Fixed:` and `Not yet:`, are what its comment says. Claude wrote them from the commits: check them, and edit them as needed. An issue with a `Not yet:` point gets the message for a part, and the release with the rest can comment on it again. When nothing is missing, delete its points.'
        '- **Maybe fixed:** a pull request or a commit names the issue without saying that it fixes it, or Claude could not tell what a part of the fix does for it. An issue that is still open stays open: close it yourself.'
        '- **Change the message:** edit it at the top of the section. For one issue only, add `  - Message: ` and its message under the issue. Keep each message and each point on one line.'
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

# The comments that the ticked boxes of a section ask for. Stops at the first line that is not as expected.
function Read-Section([string]$text, $listed) {
    $messages = @{}
    $entries = [Collections.Generic.List[object]]::new()
    foreach ($line in $text.Split("`n")) {
        if (-not $line.Trim() -or $line -match '^#+ ') { continue }
        if ($line -match '^\*\*(Message|Message for a part):\*\*\s*(\S.*?)\s*$') {
            $messages[$Matches[1]] = $Matches[2]
        } elseif ($line -match '^[-*+] \[([ x])\] \[#(\d{1,9})\]\(') {
            $number = [int]$Matches[2]
            if ($listed.number -notcontains $number) { throw "Issue $number is not one that the run listed." }
            if ($entries.Number -contains $number) { throw "Issue $number is there twice." }
            $entries.Add(@{ Number = $number; Ticked = $Matches[1] -ne ' '; Message = @(); Fixed = @(); 'Not yet' = @() })
        } elseif ($entries -and $line -match '^\s+[-*+] (Message|Fixed|Not yet):\s*(\S.*?)\s*$') {
            $entries[-1][$Matches[1]] += $Matches[2]
        } else {
            throw "This line can't be read: $line"
        }
    }
    foreach ($entry in $entries.Where({ $_.Ticked })) {
        $part = $entry['Not yet'].Count -gt 0
        $kind = $part ? 'Message for a part' : 'Message'
        $message = $entry.Message ? $entry.Message[0] : $messages[$kind]
        if (-not $message) { throw "Issue $($entry.Number) has no message, and the section of Stride $version has no line '**$kind`:**'." }
        if ($part -and -not $entry.Fixed) { throw "Issue $($entry.Number) has a 'Not yet:' point, but none that says what is fixed." }
        $points = @($entry.Fixed.ForEach({ "- **Fixed:** $_" })) + @($entry['Not yet'].ForEach({ "- **Not yet:** $_" }))
        @{ Number = $entry.Number; Part = $part; Message = $points ? "$message`n`n$($points -join "`n")" : $message }
    }
}

# Gives the milestone of the release to an issue that has none. Returns what the summary says about it.
function Set-Milestone([int]$number, [string]$current, $milestone) {
    if ($current) { return "$(Format-Text $current), as before" }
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
    $listed = @(Get-Content $issuesFile -Raw | ConvertFrom-Json)
    $comments = @(Read-Section $section[0].Text $listed)

    # A patch release can come after its milestone was closed
    $milestone = (Invoke-Native gh api --paginate --slurp "repos/$Repository/milestones?state=all&per_page=100" | ConvertFrom-Json).ForEach({ $_ }).Where({ $_.title -eq $majorMinor })[0]
    $issues = if ($comments) { Get-RepositoryFields $comments.Number { "issue(number: $($args[0])) { milestone { title } }" } }

    $results = [Collections.Generic.List[string]]::new()
    foreach ($entry in $comments) {
        $result = $null
        try {
            $ourComment = (Get-OurComments $entry.Number)[$entry.Number]
            $action = Get-Action $ourComment
            $edits = $action -eq 'edit' -and -not $entry.Part
            $versions = $edits ? (Get-EditedVersions $ourComment) : $version
            $body = "$($entry.Message)`n`n<!-- stride-released: $($versions.ForEach({ "releases/$_" }) -join ' ')$($entry.Part ? ' in part' : '') -->"
            $item = $listed.Where({ $_.number -eq $entry.Number })[0]
            if ($action -ne $item.action -or "$($ourComment.Versions)" -ne $item.versions) {
                # Such as a comment that an earlier try of this job posted
                $result = 'skipped: our comment changed since the list'
            } elseif (-not $edits) {
                # A comment about a part never replaces the one that says another version has the whole fix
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
        # The milestone is the release that has the whole fix
        $milestoneResult = $entry.Part ? 'none, only a part' : (Set-Milestone $entry.Number $issues["$($entry.Number)"].milestone.title $milestone)
        Write-Output "$($entry.Number): $result, milestone: $milestoneResult"
        $results.Add("| [#$($entry.Number)](https://github.com/$Repository/issues/$($entry.Number)) | $result | $milestoneResult | $($entry.Message.Replace('|', '\|') -replace '\n+', '<br>') |")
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
