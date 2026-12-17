# upgrade-guide.ps1 <guide> <guide-url> <repo> <bullets> <outdir> [-Published]
#
# Ties the release notes of an engine release to the upgrade guide of their version
# (docs/upgrade/X.Y.md, published as en/upgrade/X.Y.md), which alone describes the breaking and
# behavior changes. Reads, in <outdir>:
#   range-prs.txt      the pull requests of the release, one number per line;
#   labeled-prs.tsv    those labeled breaking-change or behavioral-change: number, labels, title;
#   guide-prs.txt      the pull requests of those two kinds that changed docs/upgrade/ themselves.
# The model ends <bullets> with an "### 💥 Upgrade check" subheading: one entry for each change that
# a developer must act on. This script removes it from <bullets>, and checks each entry against the
# guide: covered when a section of the guide, a "Needs your review" section or an upgrade step,
# cites one of its pull requests (each section ends with a "Changed by" line that links them), a
# section of the page of an earlier version next to <guide> too (a change that also shipped in a
# patch release of that version), or when the pull request changed the guide (it brought its own
# step or section). A labeled pull
# request that no entry cites and the guide doesn't cover is only listed, for a maintainer to judge
# the label.
# <guide> may not exist (no guide page yet), and <guide-url> is then empty.
# Writes, in <outdir>:
#   breaking.md        the body's "## ⚠️ Breaking and behavior changes": the sections of "Needs your
#                      review" that cite a pull request of the release, linked, in the order of the
#                      guide, then a line about the upgrade steps that cite one, then a CAUTION
#                      block with the entries that no section covers, which Deploy checks again
#                      (check-release-notes.ps1), except with -Published, for a release already
#                      published (empty when there is none of the three);
#   guide-check.md     the changes that no section covers, and those labeled pull requests, for the
#                      run summary (empty when none);
#   review-section.md  the guide's "## Needs your review" as it is, or its heading and introduction
#                      when the guide has none, for the draft of the missing sections;
#   review-missing.md  the changes that no section covers, one bullet each, for that draft.
# Prints a summary line.
param(
    [Parameter(Mandatory)][AllowEmptyString()][string]$Guide,
    [Parameter(Mandatory)][AllowEmptyString()][string]$GuideUrl,
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$Bullets,
    [Parameter(Mandatory)][string]$OutDir,
    [switch]$Published
)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
. "$PSScriptRoot/guide-sections.ps1"

$reviewIntro = 'Most of these changes only matter if you use the API or feature they name. A removed API shows up as a build error. A change that gives no error says what to check.'

function Read-Lines([string]$path) {
    if (Test-Path -LiteralPath $path) { @([IO.File]::ReadAllText($path, $utf8).Replace("`r", '').Split("`n") | Where-Object { $_ -ne '' }) } else { @() }
}

function New-Set([string[]]$items) {
    $set = [Collections.Generic.HashSet[string]]::new()
    foreach ($item in $items) { [void]$set.Add($item) }
    , $set
}

$rangePrs = New-Set (Read-Lines (Join-Path $OutDir 'range-prs.txt'))
$guidePrs = New-Set (Read-Lines (Join-Path $OutDir 'guide-prs.txt'))
$labeled = [ordered]@{}
foreach ($line in Read-Lines (Join-Path $OutDir 'labeled-prs.tsv')) {
    $f = $line.Split("`t", 3)
    $labeled[$f[0]] = [pscustomobject]@{ Labels = $f[1]; Title = $(if ($f.Count -gt 2) { $f[2] } else { '' }) }
}

$guideExists = $Guide -and (Test-Path -LiteralPath $Guide)
$version = [IO.Path]::GetFileNameWithoutExtension($Guide)
$guideName = if ($version) { "docs/upgrade/$version.md" } else { 'the upgrade guide' }
$read = Read-Guide $Guide $Repo $GuideUrl
$sections = @($read.Sections | Where-Object Review)
$reviewSection = if ($read.ReviewLines.Count) { $read.ReviewLines -join "`n" } else { "## $ReviewHeading`n`n$reviewIntro" }
[IO.File]::WriteAllText((Join-Path $OutDir 'review-section.md'), "$reviewSection`n", $utf8)

# A pull request that also shipped in a patch release of an earlier version has its section in the page of that version.
$covering = New-Set @($guidePrs)
foreach ($s in @($read.Sections) + @(Read-EarlierGuides $Guide $Repo)) { foreach ($n in $s.PullRequests) { [void]$covering.Add($n) } }

# The "Upgrade check" leaves the list; its entries (a bullet and its continuation lines) are kept.
$out = [Collections.Generic.List[string]]::new()
$entries = [Collections.Generic.List[string]]::new()
$inCheck = $false
foreach ($line in [IO.File]::ReadAllText($Bullets, $utf8).Replace("`r", '').TrimEnd("`n").Split("`n")) {
    if ($line -match '^#{1,4} ') { $inCheck = $line -match '\bUpgrade check\b' }
    if (-not $inCheck) { $out.Add($line); continue }
    if ($line -match '^- ') { $entries.Add($line) }
    elseif ($line -match '^\s+\S' -and $entries.Count) { $entries[$entries.Count - 1] += ' ' + $line.Trim() }
}
while ($out.Count -and $out[-1] -eq '') { $out.RemoveAt($out.Count - 1) }
[IO.File]::WriteAllText($Bullets, ($out -join "`n") + "`n", $utf8)

function Get-LabelNote([string]$number) {
    if (-not $labeled.Contains($number)) { return 'not labeled' }
    $names = $labeled[$number].Labels -split ',' | ForEach-Object { '`' + $_ + '`' }
    'labeled ' + ($names -join ', ')
}

# The changes that no section covers: the model's entries, drafted for the guide. A labeled PR that no entry
# cites is only listed: the label is often wider than what a developer must act on, so a maintainer judges it.
$missing = [Collections.Generic.List[string]]::new()
$gaps = [Collections.Generic.List[string]]::new()
$unlisted = [Collections.Generic.List[string]]::new()
$cited = [Collections.Generic.HashSet[string]]::new()
foreach ($entry in $entries) {
    $prs = Get-PullRequests $entry $Repo
    foreach ($n in $prs) { [void]$cited.Add($n) }
    if ($prs | Where-Object { $covering.Contains($_) }) { continue }
    $missing.Add($entry)
    $text = ($entry -replace '\s*\((?:[^()]|\([^()]*\))*\)\s*$', '').Substring(2)
    $gaps.Add("- $text ($(($prs | ForEach-Object { "[#$_]($(Get-PrUrl $Repo $_)), $(Get-LabelNote $_)" }) -join '; '))")
}
foreach ($n in $labeled.Keys) {
    if ($cited.Contains($n) -or $covering.Contains($n)) { continue }
    $unlisted.Add("- [#$n]($(Get-PrUrl $Repo $n)) $($labeled[$n].Title) ($(Get-LabelNote $n))")
}
[IO.File]::WriteAllText((Join-Path $OutDir 'review-missing.md'), $(if ($missing.Count) { ($missing -join "`n") + "`n" } else { '' }), $utf8)

$check = [Collections.Generic.List[string]]::new()
if ($gaps.Count) {
    $check.Add('### ⚠️ Upgrade guide gaps')
    $check.Add('')
    $what = "These changes break existing projects or need developers to act after upgrading, and $guideName has no section for them: no section of it, Needs your review or upgrade step, cites their pull requests, nor a section of the page of an earlier version (a change that also shipped in one of its patch releases), and they didn't change the guide."
    if ($Published) {
        $check.Add("$what The release is published, so its notes don't list them. Write their sections in the guide (the draft below has one for each), merge them and deploy the docs, then generate the notes again to list them in Breaking and behavior changes.")
    }
    else {
        $check.Add("$what The draft lists them at the end of Breaking and behavior changes, under Not in the upgrade guide yet, and Deploy doesn't publish while one is left there. For each, either write its section in the guide (the draft below has one for each), merge it and deploy the docs, so that Deploy turns the bullet into its entry of Breaking and behavior changes; or delete the bullet from the draft release, to drop it.")
    }
    $check.Add('')
    $check.AddRange($gaps)
}
if ($unlisted.Count) {
    if ($check.Count) { $check.Add('') }
    $check.Add('### Labels to check')
    $check.Add('')
    $check.Add("These pull requests are labeled breaking or behavioral, but the generator found nothing a developer must check or change after upgrading, and $guideName has no section for them. Remove the label if the generator is right, or write the section.")
    $check.Add('')
    $check.AddRange($unlisted)
}
[IO.File]::WriteAllText((Join-Path $OutDir 'guide-check.md'), $(if ($check.Count) { ($check -join "`n") + "`n" } else { '' }), $utf8)

# Breaking and behavior changes: the sections that cite a pull request of the release, in the order of the guide, the
# upgrade steps that cite one, then the changes that no section covers yet.
$inRange = { $_.PullRequests | Where-Object { $rangePrs.Contains($_) } }
$known = @(if ($GuideUrl) { $sections | Where-Object $inRange })
$steps = @(if ($GuideUrl) { $read.Sections | Where-Object Step | Where-Object $inRange })
# The CAUTION block is only for the release manager of a draft: a published release never gets it (-Published).
$caution = @(if (-not $Published) { $missing })
$breaking = [Collections.Generic.List[string]]::new()
if ($known.Count -or $steps.Count -or $caution.Count) {
    $breaking.Add($BreakingHeading)
    $breaking.Add('')
    if ($known.Count) {
        $breaking.Add((Get-BreakingIntro $known.Count $version $GuideUrl))
        $breaking.Add('')
        foreach ($s in $known) { $breaking.Add((Format-BreakingEntry $s $Repo @($s.PullRequests | Where-Object { $rangePrs.Contains($_) }))) }
        $breaking.Add('')
    }
    if ($steps.Count) {
        $breaking.Add((Get-StepsLine $steps $GuideUrl ($known.Count -gt 0)))
        $breaking.Add('')
    }
    if ($caution.Count) { $breaking.AddRange([string[]]@(Format-Caution $caution)) }
}
[IO.File]::WriteAllText((Join-Path $OutDir 'breaking.md'), $(if ($breaking.Count) { ($breaking -join "`n").TrimEnd("`n") + "`n" } else { '' }), $utf8)

"Upgrade guide $(if ($guideExists) { $guideName } else { 'none' }): $($known.Count) of $($sections.Count) Needs your review sections cite a PR of the release, and $($steps.Count) upgrade steps; $($entries.Count) changes to check from the notes, $($missing.Count) without a section; $($labeled.Count) labeled PRs, $($unlisted.Count) of them neither listed nor in the guide."
