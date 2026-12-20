# suggest-highlights.ps1 -Page <X.Y.md> -Suggestion <model output> -OutDir <dir>
#
# Builds the suggested `## Highlights` of a docs release notes page from the model's answer, which has one `###`
# section per section of the page, each with a marker on the line after its title:
#   <!-- keep -->            the section stays as it is: its text is copied from the page, never from the model;
#   <!-- changed: <why> -->  the model's rewrite of the section;
#   <!-- new: <why> -->      a new section;
#   <!-- remove: <why> -->   the section goes.
# A section of the page that the answer doesn't name stays, after the section of the page before it. The text of
# Highlights before its first section always stays as it is.
# Writes to OutDir: highlights-current.md and highlights-suggested.md (the `## Highlights` section of the page, and the
# suggested one, both with LF line endings and one blank line between sections, so that a diff of the two shows only
# what changed), and highlights-changes.md (one bullet per change, with its reason, and a warning per answer section
# that couldn't be used). Prints the number of changes.
param(
    [Parameter(Mandatory)][string]$Page,
    [Parameter(Mandatory)][string]$Suggestion,
    [Parameter(Mandatory)][string]$OutDir
)
$ErrorActionPreference = 'Stop'

# The `###` sections of a block of lines (outside code fences), each as its title and its lines, title included, without
# its trailing blank lines; and the lines before the first one.
function Split-Sections([string[]]$lines) {
    $preamble = [Collections.Generic.List[string]]::new()
    $sections = [Collections.Generic.List[object]]::new()
    $fence = $false
    foreach ($line in $lines) {
        if ($line -match '^\s*(```|~~~)') { $fence = -not $fence }
        if (-not $fence -and $line -match '^### +(.+?)\s*$') {
            $sections.Add([pscustomobject]@{ Title = $Matches[1]; Lines = [Collections.Generic.List[string]]::new() })
        }
        if ($sections.Count) { $sections[-1].Lines.Add($line) } else { $preamble.Add($line) }
    }
    foreach ($s in $sections) { while ($s.Lines.Count -gt 1 -and -not $s.Lines[-1].Trim()) { $s.Lines.RemoveAt($s.Lines.Count - 1) } }
    [pscustomobject]@{ Preamble = $preamble; Sections = $sections }
}

function Get-Key([string]$title) { ($title -replace '\s+', ' ').Trim().ToLowerInvariant() }

function Format-Highlights($preamble, $sections) {
    $blocks = [Collections.Generic.List[string]]::new()
    $text = ($preamble -join "`n").Trim()
    if ($text) { $blocks.Add($text) }
    foreach ($s in $sections) { $blocks.Add($s.Lines -join "`n") }
    "## Highlights`n`n" + ($blocks -join "`n`n") + "`n"
}

# The `## Highlights` section of the page.
$highlights = [Collections.Generic.List[string]]::new()
$on = $false
$fence = $false
foreach ($line in (Get-Content -LiteralPath $Page -Encoding utf8)) {
    if ($line -match '^\s*(```|~~~)') { $fence = -not $fence }
    if (-not $fence -and $line -match '^## ') { $on = $line -match '^## +Highlights\b'; continue }
    if ($on) { $highlights.Add($line) }
}
$current = Split-Sections $highlights
$byKey = @{}
for ($i = 0; $i -lt $current.Sections.Count; $i++) { $byKey[(Get-Key $current.Sections[$i].Title)] = $i }

# The answer, from its first section on.
$answer = Split-Sections (Get-Content -LiteralPath $Suggestion -Encoding utf8)

# Each entry: the section to write (none for a removed one), and the index of the page section it stands for, or -1.
$entries = [Collections.Generic.List[object]]::new()
$changes = [Collections.Generic.List[string]]::new()
$warnings = [Collections.Generic.List[string]]::new()
$named = @{}
foreach ($s in $answer.Sections) {
    $index = $byKey[(Get-Key $s.Title)]
    if ($null -eq $index) { $index = -1 }
    $kind = $null; $why = ''
    $markerAt = -1
    for ($j = 1; $j -lt $s.Lines.Count; $j++) {
        if (-not $s.Lines[$j].Trim()) { continue }
        if ($s.Lines[$j] -match '^\s*<!--\s*(keep|changed|new|remove)\b\s*:?\s*(.*?)\s*-->\s*$') {
            $kind = $Matches[1]; $why = $Matches[2]; $markerAt = $j
        }
        break
    }
    if ($markerAt -ge 0) {
        $s.Lines.RemoveAt($markerAt)
        # The blank line after the marker goes with it.
        if ($markerAt -lt $s.Lines.Count -and -not $s.Lines[$markerAt].Trim() -and -not $s.Lines[$markerAt - 1].Trim()) { $s.Lines.RemoveAt($markerAt) }
    }
    if (-not $kind) { $kind = if ($index -ge 0) { 'changed' } else { 'new' } }
    if ($index -ge 0 -and $named.ContainsKey($index)) { $warnings.Add("The answer has the section ``$($s.Title)`` twice: only the first one is used."); continue }
    switch ($kind) {
        'keep' {
            if ($index -lt 0) { $warnings.Add("The answer keeps a section the page doesn't have, ``$($s.Title)``: left out."); continue }
            $entries.Add([pscustomobject]@{ Section = $current.Sections[$index]; Index = $index })
        }
        'remove' {
            if ($index -lt 0) { $warnings.Add("The answer removes a section the page doesn't have, ``$($s.Title)``: ignored."); continue }
            $entries.Add([pscustomobject]@{ Section = $null; Index = $index })
            $changes.Add("- **Remove** ``$($s.Title)``$(if ($why) { ": $why" })")
        }
        default {
            if ($index -ge 0 -and ($s.Lines -join "`n") -eq ($current.Sections[$index].Lines -join "`n")) {
                $entries.Add([pscustomobject]@{ Section = $current.Sections[$index]; Index = $index })
            }
            elseif ($index -ge 0) {
                $entries.Add([pscustomobject]@{ Section = $s; Index = $index })
                $changes.Add("- **Changed** ``$($s.Title)``$(if ($why) { ": $why" })")
            }
            else {
                $entries.Add([pscustomobject]@{ Section = $s; Index = -1 })
                $changes.Add("- **New** ``$($s.Title)``$(if ($why) { ": $why" })")
            }
        }
    }
    if ($index -ge 0) { $named[$index] = $true }
}

# The page sections the answer doesn't name stay, after the entry of the page section before them.
for ($i = 0; $i -lt $current.Sections.Count; $i++) {
    if ($named.ContainsKey($i)) { continue }
    $at = 0
    for ($k = 0; $k -lt $entries.Count; $k++) { if ($entries[$k].Index -ge 0 -and $entries[$k].Index -lt $i) { $at = $k + 1 } }
    $entries.Insert($at, [pscustomobject]@{ Section = $current.Sections[$i]; Index = $i })
    $warnings.Add("The answer doesn't name the section ``$($current.Sections[$i].Title)``: it stays as it is.")
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText((Join-Path $OutDir 'highlights-current.md'), (Format-Highlights $current.Preamble $current.Sections), $utf8)
[IO.File]::WriteAllText((Join-Path $OutDir 'highlights-suggested.md'),
    (Format-Highlights $current.Preamble @($entries | Where-Object Section | ForEach-Object Section)), $utf8)
$report = @($changes) + @($warnings | ForEach-Object { "- ⚠️ $_" })
[IO.File]::WriteAllText((Join-Path $OutDir 'highlights-changes.md'), (($report -join "`n") + $(if ($report.Count) { "`n" })), $utf8)
$changes.Count
