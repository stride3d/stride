# check-release-notes.ps1 -Body <file> -Guide <file> -GuideUrl <url> -Repo <owner/name> -OutDir <dir> [-WarnOnly]
#
# Run by Deploy before it signs or publishes anything, on the body of the draft release as the release manager saved
# it, which is what gets published: it never adds back what they removed. No model.
#   Not in the upgrade guide yet: each bullet left in that CAUTION block of Breaking and behavior changes
#     (upgrade-guide.ps1 writes it) becomes the entry of the guide's section that cites one of its pull requests, now
#     that the section is there: in the page of the version, else in the page of an earlier version (a change that also
#     shipped in a patch release of it). The entry goes in the order of the guide, and the intro of the list counts the
#     entries again. A bullet that no section covers fails the check. The block goes once it is empty.
#   Links: each link to doc.stride3d.net answers, with its anchor (check-doc-links.ps1).
# <guide> is the page of the version on the default branch now, next to the pages of the earlier versions, and
# <guide-url> its address, empty when the version has no page yet.
# Writes <outdir>/body.md when the body changed, and a report to the step summary. Exits with 1 when a check fails,
# unless -WarnOnly: it then only warns, and drops the block with the bullets left in it, which is never published.
param(
    [Parameter(Mandatory)][string]$Body,
    [Parameter(Mandatory)][AllowEmptyString()][string]$Guide,
    [Parameter(Mandatory)][AllowEmptyString()][string]$GuideUrl,
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$OutDir,
    [switch]$WarnOnly
)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
. "$PSScriptRoot/guide-sections.ps1"
New-Item -ItemType Directory -Force $OutDir | Out-Null

$original = [IO.File]::ReadAllText($Body, $utf8).Replace("`r", '').TrimEnd("`n")
$lines = [Collections.Generic.List[string]]::new([string[]]$original.Split("`n"))
$sections = @(if ($GuideUrl) { (Read-Guide $Guide $Repo $GuideUrl).Sections })
$earlier = @(Read-EarlierGuides $Guide $Repo)

# The CAUTION block: the run of quoted lines that holds the marker.
$markerStart = $CautionMarker.Substring(0, $CautionMarker.IndexOf(':'))
$start = -1
$end = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -notmatch '^>') { continue }
    $j = $i
    while ($j + 1 -lt $lines.Count -and $lines[$j + 1] -match '^>') { $j++ }
    if (($lines.GetRange($i, $j - $i + 1) -join "`n").Contains($markerStart)) { $start = $i; $end = $j; break }
    $i = $j
}

# Its bullets, each a range of lines: a "> - " line and the quoted lines that continue it.
$left = [Collections.Generic.List[string]]::new()
$added = [Collections.Generic.List[string]]::new()
if ($start -ge 0) {
    $bullets = [Collections.Generic.List[object]]::new()
    for ($i = $start; $i -le $end; $i++) {
        if ($lines[$i] -match '^>\s?[-*] ') { $bullets.Add([pscustomobject]@{ First = $i; Last = $i }) }
        elseif ($bullets.Count -and $bullets[-1].Last -eq $i - 1 -and $lines[$i] -match '^>\s+\S') { $bullets[-1].Last = $i }
    }
    $resolved = [Collections.Generic.HashSet[int]]::new()
    $entries = [Collections.Generic.List[object]]::new()
    $listed = $original
    # The order of the guide: the sections of the page of the version, then those of the earlier pages, newest first.
    $order = @{}
    foreach ($s in @($sections) + @($earlier)) { if (-not $order.Contains("$($s.Url)#$($s.Anchor)")) { $order["$($s.Url)#$($s.Anchor)"] = $order.Count } }
    foreach ($b in $bullets) {
        $text = ($lines.GetRange($b.First, $b.Last - $b.First + 1) | ForEach-Object { $_ -replace '^>\s?', '' }) -join ' '
        $prs = @((Get-PullRequests $text $Repo) + @([regex]::Matches($text, '(?<![\w/\[])#(\d+)\b') | ForEach-Object { $_.Groups[1].Value }) | Select-Object -Unique)
        # The sections of the page of the version that cite one of its pull requests, else those of the newest earlier
        # page that has one: a change that also shipped in a patch release of that version.
        $covering = @($sections | Where-Object { $s = $_; $prs | Where-Object { $s.PullRequests -contains $_ } })
        if (-not $covering.Count) {
            $covering = @($earlier | Where-Object { $s = $_; $prs | Where-Object { $s.PullRequests -contains $_ } })
            if ($covering.Count) { $page = $covering[0].Url; $covering = @($covering | Where-Object Url -eq $page) }
        }
        if (-not $covering.Count) { $left.Add($text); continue }
        foreach ($i in $b.First..$b.Last) { [void]$resolved.Add($i) }
        foreach ($s in $covering) {
            # A section that the list links to already, or that another bullet added, is listed once.
            if ($listed.Contains("($($s.Url)#$($s.Anchor))")) { continue }
            $entry = Format-BreakingEntry $s $Repo @($prs | Where-Object { $s.PullRequests -contains $_ })
            $entries.Add([pscustomobject]@{ Line = $entry; Section = $s; Order = $order["$($s.Url)#$($s.Anchor)"] })
            $added.Add($entry)
            $listed += "`n$entry"
        }
    }

    # The block without the bullets that became entries, or without the block when none is left. The block is for the
    # release manager only: with -WarnOnly, the bullets left go with it, so that it is never published.
    if ($left.Count -and -not $WarnOnly) {
        for ($i = $end; $i -ge $start; $i--) { if ($resolved.Contains($i)) { $lines.RemoveAt($i) } }
    }
    else {
        $count = $end - $start + 1
        if ($start + $count -lt $lines.Count -and $lines[$start + $count] -eq '') { $count++ }
        $lines.RemoveRange($start, $count)
    }

    # The section ends at the next section or at the separator before the detailed list.
    $sectionEnd = '^(## |---\s*$)'
    $heading = $lines.FindIndex([Predicate[string]] { param($l) $l -match $BreakingHeadingPattern })

    # Each entry goes before the first entry of a section that comes after its own in the guide, else after the last
    # entry. Without entries, the list and its intro go before the line about the upgrade steps, else where the block
    # starts.
    foreach ($e in $entries) {
        $before = -1
        $last = -1
        $steps = -1
        if ($heading -ge 0) {
            for ($i = $heading + 1; $i -lt $lines.Count -and $lines[$i] -notmatch $sectionEnd; $i++) {
                if ($lines[$i] -match $StepsLinePattern) { if ($steps -lt 0) { $steps = $i }; continue }
                if ($lines[$i] -notmatch $BreakingEntryPattern) { continue }
                $last = $i
                $target = $Matches[1] -replace '^\[[^\]]*\]\(|\)$', ''
                if ($before -lt 0 -and $order.Contains($target) -and $order[$target] -gt $e.Order) { $before = $i }
            }
        }
        if ($before -ge 0) { $lines.Insert($before, $e.Line) }
        elseif ($last -ge 0) { $lines.Insert($last + 1, $e.Line) }
        else {
            $at = if ($steps -ge 0) { $steps } else { $start }
            $lines.InsertRange($at, [string[]]@((Get-BreakingIntro 0 ([IO.Path]::GetFileNameWithoutExtension($e.Section.Url)) $e.Section.Url), '', $e.Line, ''))
        }
    }

    # The intro counts the entries again, and goes without them; the line about the upgrade steps says "also" after
    # entries only. A section left with nothing but its heading goes.
    $heading = $lines.FindIndex([Predicate[string]] { param($l) $l -match $BreakingHeadingPattern })
    if ($heading -ge 0) {
        $count = 0
        $intro = -1
        for ($i = $heading + 1; $i -lt $lines.Count -and $lines[$i] -notmatch $sectionEnd; $i++) {
            if ($lines[$i] -match $BreakingEntryPattern) { $count++ }
            elseif ($intro -lt 0 -and $lines[$i] -match $BreakingIntroPattern) { $intro = $i }
            elseif ($lines[$i] -match $StepsLinePattern) { $lines[$i] = $lines[$i] -replace '^The project upgrade (also )?', "The project upgrade $(if ($count) { 'also ' })" }
        }
        if ($intro -ge 0 -and $count) { $lines[$intro] = $lines[$intro] -replace '^\d+ changes?', (Format-ChangeCount $count) }
        elseif ($intro -ge 0) {
            $lines.RemoveAt($intro)
            if ($intro -lt $lines.Count -and $lines[$intro] -eq '') { $lines.RemoveAt($intro) }
        }
        $next = $heading + 1
        while ($next -lt $lines.Count -and $lines[$next] -notmatch $sectionEnd -and -not $lines[$next].Trim()) { $next++ }
        if ($next -ge $lines.Count -or $lines[$next] -match $sectionEnd) { $lines.RemoveRange($heading, $next - $heading) }
    }
}

$text = ($lines -join "`n") + "`n"
if ($text -ne "$original`n") { [IO.File]::WriteAllText((Join-Path $OutDir 'body.md'), $text, $utf8) }

# The links of the body as it will be published.
$checked = Join-Path $OutDir 'checked-body.md'
[IO.File]::WriteAllText($checked, $text, $utf8)
$dead = @(& "$PSScriptRoot/check-doc-links.ps1" -Body $checked)

# The report.
$failed = $left.Count -or $dead.Count
$level = if ($WarnOnly) { 'warning' } else { 'error' }
$report = [Collections.Generic.List[string]]::new()
$report.Add('## Release notes check')
$report.Add('')
if ($WarnOnly -and $failed) {
    $report.Add('> [!WARNING]')
    $report.Add('> Deployed with `skip-notes-check`: the changes below that have no section are left out of the published notes, and the links below that fail are published as they are. Edit the release afterwards.')
    $report.Add('')
}
if ($added.Count) {
    $report.Add('Breaking and behavior changes gets these entries, for changes of Not in the upgrade guide yet that the upgrade guide now covers:')
    $report.Add('')
    $report.AddRange($added)
    $report.Add('')
}
if ($left.Count) {
    $message = if ($WarnOnly) {
        "$($left.Count) change(s) under Not in the upgrade guide yet have no section in the upgrade guide: with skip-notes-check, they are dropped from the published notes, with the block."
    }
    else {
        "$($left.Count) change(s) under Not in the upgrade guide yet have no section in the upgrade guide: merge the guide section and deploy the docs, or delete the bullet from the draft, then re-run Deploy."
    }
    echo "::$level::$message"
    $report.Add("**$message**")
    $report.Add('')
    foreach ($l in $left) { $report.Add($l) }
    $report.Add('')
}
if ($dead.Count) {
    $message = "$($dead.Count) link(s) to doc.stride3d.net don't answer, or lack their anchor: deploy the docs (stride-docs-deploy-azure.yml in stride-docs, slot production), or fix the link in the draft, then re-run Deploy."
    echo "::$level::$message"
    $report.Add("**$message**")
    $report.Add('')
    $report.AddRange([string[]]$dead)
    $report.Add('')
}
if (-not $failed) {
    $report.Add("The links to doc.stride3d.net answer$(if ($start -ge 0) { ', and the upgrade guide covers every change of Not in the upgrade guide yet' }).")
}
if ($env:GITHUB_STEP_SUMMARY) { [IO.File]::AppendAllText($env:GITHUB_STEP_SUMMARY, ($report -join "`n") + "`n", $utf8) }
else { $report }

if ($failed -and -not $WarnOnly) { exit 1 }
