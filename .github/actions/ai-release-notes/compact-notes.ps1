# compact-notes.ps1 -Body <file> -Format discord|changelog -Version <X.Y.Z> -Url <release url> [-Title <title>] [-Date <date>]
#
# The short form of a release body that the ai-release-notes action wrote (or a maintainer edited). It reads the body
# up to the `---` before the detailed list, without the HTML comments, the line of links and the index of Highlights.
# Prints:
#   discord    the announcement for Discord, with a link to the release: its intro, each `###` section of Highlights
#              as "emoji **Title**: lead" (the lead is the section's first paragraph), the bullets of "And also" (or
#              of Highlights when it has no section) as they are, the titles of Breaking and behavior changes, and
#              the thanks;
#   changelog  the entry of the release for the `## Changelog` of the docs release notes: its intro (without one, the
#              leads of its Highlights when it has at most three sections), the link to the release, and Breaking and
#              behavior changes: the titles of its list, or their count when it has more than five.
# Neither has the line of Breaking and behavior changes about the upgrade steps.
param(
    [Parameter(Mandatory)][string]$Body,
    [Parameter(Mandatory)][ValidateSet('discord', 'changelog')][string]$Format,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Url,
    [string]$Title = "Stride $Version",
    [string]$Date = [DateTime]::UtcNow.ToString('MMMM d, yyyy', [Globalization.CultureInfo]::InvariantCulture)
)
$ErrorActionPreference = 'Stop'

# The paragraphs of a block of lines: blank lines split them, and the lines of one are joined.
function Get-Paragraphs([string[]]$lines) {
    $paragraphs = [Collections.Generic.List[string]]::new()
    $current = [Collections.Generic.List[string]]::new()
    foreach ($line in $lines + '') {
        if ($line.Trim()) { $current.Add($line.Trim()); continue }
        if ($current.Count) { $paragraphs.Add($current -join ' '); $current.Clear() }
    }
    $paragraphs
}

# The prose of a block: no image, note, table, code or heading.
function Test-Prose([string]$paragraph) { $paragraph -notmatch '^(!\[|>|\||```|~~~|<|#)' }

# The top-level bullets of a block, each with its continuation lines joined.
function Get-Bullets([string[]]$lines) {
    $bullets = [Collections.Generic.List[string]]::new()
    foreach ($line in $lines) {
        if ($line -match '^[-*] (.+)$') { $bullets.Add($Matches[1].Trim()) }
        elseif ($line -match '^\s+\S' -and $bullets.Count -and $line -notmatch '^\s+[-*] ') { $bullets[$bullets.Count - 1] += ' ' + $line.Trim() }
    }
    $bullets
}

# The body before the detailed list, without HTML comments.
$text = [IO.File]::ReadAllText($Body).Replace("`r", '')
$text = [regex]::Replace($text, '<!--.*?-->', '', 'Singleline')
$lines = $text.Split("`n")
$end = [Array]::FindIndex($lines, [Predicate[string]] { param($l) $l -match "^(---\s*$|## What.s Changed)" })
if ($end -eq 0) { $lines = @() } elseif ($end -gt 0) { $lines = $lines[0..($end - 1)] }

function New-Section([string]$heading) {
    $emoji = ''
    $name = $heading
    if ($heading -match '^(\S+)\s+(.+)$' -and $Matches[1] -notmatch '[\p{L}\p{Nd}]') { $emoji = $Matches[1]; $name = $Matches[2] }
    [pscustomobject]@{ Emoji = $emoji; Name = $name; Lines = [Collections.Generic.List[string]]::new() }
}

# The intro, then the sections: the `###` sections of Highlights, and the `##` sections after it. The lines of
# Highlights before its first `###` are its bullets when it has no section, else its index.
$intro = [Collections.Generic.List[string]]::new()
$sections = [Collections.Generic.List[object]]::new()
$highlights = $null
$fence = $false
foreach ($line in $lines) {
    if ($line -match '^\s*(```|~~~)') { $fence = -not $fence }
    if (-not $fence -and $line -match '^## (.+?)\s*$') {
        $section = New-Section $Matches[1]
        $highlights = if ($section.Name -eq 'Highlights') { $section } else { $null }
        $sections.Add($section)
    }
    elseif (-not $fence -and $highlights -and $line -match '^### (.+?)\s*$') {
        $highlights.Lines.Clear()
        $sections.Add((New-Section $Matches[1]))
    }
    elseif ($sections.Count) { $sections[$sections.Count - 1].Lines.Add($line) }
    elseif ($line -notmatch '^📖') { $intro.Add($line) }
}

$introText = (Get-Paragraphs $intro | Where-Object { Test-Prose $_ }) -join ' '
$items = [Collections.Generic.List[string]]::new()
$leads = [Collections.Generic.List[string]]::new()
$thanks = ''
$breaking = ''
foreach ($s in $sections) {
    $label = if ($s.Emoji) { "$($s.Emoji) " } else { '' }
    switch -Regex ($s.Name) {
        '^(And also|Highlights)$' { foreach ($b in Get-Bullets $s.Lines) { $items.Add($b) }; break }
        '^Breaking and behavior changes$' {
            # The linked title of each entry, "**Area:** [title](url)" or "**[title](url)**".
            $titles = @(Get-Bullets $s.Lines | ForEach-Object { if ($_ -match '^\*\*(?:[^*\[\]]+:\*\* )?(\[[^\]]+\]\([^)]+\))') { $Matches[1] } })
            if ($titles.Count) {
                $breaking = "$label**$($s.Name)**: $($titles -join ', ')"
                $items.Add($breaking)
                # Past five, the changelog gives their count, linked to the guide as the intro of the list links it.
                $guideLink = Get-Paragraphs $s.Lines | Where-Object { $_ -match '\]\(([^)\s]+#needs-your-review)\)' } | ForEach-Object { $Matches[1] } | Select-Object -First 1
                if ($titles.Count -gt 5 -and $guideLink) { $breaking = "$label**$($s.Name)**: [$($titles.Count) changes to check]($guideLink)" }
            }
            break
        }
        '^Thank you$' { $thanks = (Get-Paragraphs $s.Lines | Where-Object { Test-Prose $_ } | Select-Object -First 1); if ($thanks) { $thanks = "$label$thanks" }; break }
        default {
            $lead = Get-Paragraphs $s.Lines | Where-Object { Test-Prose $_ } | Select-Object -First 1
            $items.Add("$label**$($s.Name)**$(if ($lead) { ": $lead" })")
            # Its bold sentence, when it opens with one
            if ($lead) { $leads.Add(($lead -match '^\*\*([^*]+)\*\*' ? $Matches[1] : $lead)) }
        }
    }
}

$out = [Collections.Generic.List[string]]::new()
if ($Format -eq 'discord') {
    $out.Add("# $Title")
    $out.Add('')
    if ($introText) { $out.Add($introText); $out.Add('') }
    foreach ($item in $items) { $out.Add("- $item") }
    if ($items.Count) { $out.Add('') }
    if ($thanks) { $out.Add($thanks); $out.Add('') }
    $out.Add("Release notes: $Url")
}
else {
    $summary = if ($introText) { $introText } elseif ($leads.Count -le 3) { $leads -join ' ' }
    $out.Add("* **$Version** ($Date): $(if ($summary) { "$summary See" } else { 'see' }) the [$Title release on GitHub]($Url).")
    if ($breaking) { $out.Add("  * $breaking") }
}
$out -join "`n"
