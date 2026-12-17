# guide-sections.ps1, dot-sourced by upgrade-guide.ps1 (when the notes are generated) and check-release-notes.ps1
# (when Deploy checks the saved draft): reads the sections of an upgrade guide page, and writes the parts of the
# body's "Breaking and behavior changes", so that both write them the same way.

$GuideSiteUrl = 'https://doc.stride3d.net/en/upgrade'
$BreakingTitle = 'Breaking and behavior changes'
$BreakingHeading = "## ⚠️ $BreakingTitle"
$BreakingHeadingPattern = "^## .*$BreakingTitle\s*$"
$ReviewHeading = 'Needs your review'
$StepsHeading = 'Upgrade steps'
# The hidden line that marks the CAUTION block of the section, which lists the changes that no section covers yet.
$CautionMarker = "<!-- not-in-guide: Deploy turns each bullet into its entry of $BreakingTitle once a section of the upgrade guide cites its pull requests, and doesn't publish while one is left; delete a bullet to drop it -->"

# The anchor of a heading on the site. An upgrade step's is its ID in lower case, as stride-docs renders the step ID of
# its heading apart (Stride's upgrade log links to it too). Any other heading's is docfx's: lowercase, without
# punctuation, spaces as dashes.
function Get-Anchor([string]$title) {
    if ($title -match '^(Stride-\d+\.\d+\.\d+(\.\d+)?-[A-Z]\d+)\b') { return $Matches[1].ToLowerInvariant() }
    (($title.ToLowerInvariant() -replace '`', '') -replace '[^\p{L}\p{Nd} _-]', '') -replace ' ', '-'
}

function Get-PullRequests([string]$text, [string]$repo) {
    @([regex]::Matches($text, "github\.com/$([regex]::Escape($repo))/pull/(\d+)") | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
}

function Get-PrUrl([string]$repo, [string]$number) { "https://github.com/$repo/pull/$number" }

# The first sentence of the first paragraph of prose (not the "Since Stride" line, a note, a list, a table or code),
# without its links.
function Get-Lead([string]$text) {
    $paragraphs = ($text -split "\n\s*\n") | ForEach-Object { $_.Trim() } | Where-Object { $_ }
    foreach ($p in $paragraphs) {
        if ($p -match '^(>|\||```|~~~|[-*+] |\d+\. |<|!|#|Changed by )') { continue }
        if ($p -match '^Since Stride \d+\.\d+\.\d+(, changed in \d+\.\d+\.\d+((,| and) \d+\.\d+\.\d+)*)?$') { continue }
        $p = ($p -replace '\s*\n\s*', ' ') -replace '\[([^\]]*)\]\([^)]*\)', '$1'
        if ($p -match '^(.+?[.!?])(?=\s|$)') { return $Matches[1] }
        return $p
    }
    ''
}

# The sections of a guide page in its order, steps included, each with the pull requests it cites (each section ends
# with a "Changed by" line that links them) and the address of its page, and the lines of its "## Needs your review".
# A section is a "###" heading, except under "## Needs your review", where a "###" heading with "####" headings under
# it is an area (its Area): its "####" headings are its sections. Empty when the page doesn't exist.
function Read-Guide([string]$guide, [string]$repo, [string]$url) {
    $reviewLines = [Collections.Generic.List[string]]::new()
    $sections = [Collections.Generic.List[object]]::new()
    if ($guide -and (Test-Path -LiteralPath $guide)) {
        $lines = [IO.File]::ReadAllText($guide).Replace("`r", '').Split("`n")
        # The headings outside code blocks, by line.
        $headings = @{}
        $fence = $false
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match '^\s*(```|~~~)') { $fence = -not $fence }
            elseif (-not $fence -and $lines[$i] -match '^(#{1,6}) (.+?)\s*$') { $headings[$i] = [pscustomobject]@{ Level = $Matches[1].Length; Title = $Matches[2] } }
        }
        $order = @($headings.Keys | Sort-Object)
        # docfx gives a heading whose anchor an earlier heading of the page has the suffix -1, then -2...
        $used = [Collections.Generic.HashSet[string]]::new()
        $h2 = ''
        $area = ''
        $section = $null
        for ($i = 0; $i -lt $lines.Count; $i++) {
            $h = $headings[$i]
            if (-not $h) {
                if ($section) { [void]$section.Text.AppendLine($lines[$i]) }
            }
            else {
                $anchor = $base = Get-Anchor $h.Title
                for ($n = 1; -not $used.Add($anchor); $n++) { $anchor = "$base-$n" }
                if ($h.Level -le 2) {
                    if ($h.Level -eq 2) { $h2 = $h.Title }
                    $area = ''
                    $section = $null
                }
                elseif ($h.Level -eq 3) {
                    # An area when the next heading of level 3 or 4 is a "####".
                    $next = $order | Where-Object { $_ -gt $i -and $headings[$_].Level -le 4 } | Select-Object -First 1
                    $area = ''
                    $section = $null
                    if ($h2 -eq $ReviewHeading -and $null -ne $next -and $headings[$next].Level -eq 4) { $area = $h.Title }
                    else {
                        $section = [pscustomobject]@{ Title = $h.Title; Anchor = $anchor; Area = ''; Review = $h2 -eq $ReviewHeading; Step = $h2 -eq $StepsHeading; Text = [Text.StringBuilder]::new() }
                        $sections.Add($section)
                    }
                }
                elseif ($h.Level -eq 4 -and $area) {
                    $section = [pscustomobject]@{ Title = $h.Title; Anchor = $anchor; Area = $area; Review = $true; Step = $false; Text = [Text.StringBuilder]::new() }
                    $sections.Add($section)
                }
                elseif ($section) { [void]$section.Text.AppendLine($lines[$i]) }
            }
            if ($h2 -eq $ReviewHeading) { $reviewLines.Add($lines[$i]) }
        }
    }
    foreach ($s in $sections) {
        $s | Add-Member PullRequests (Get-PullRequests $s.Text.ToString() $repo)
        $s | Add-Member Url $url
    }
    while ($reviewLines.Count -and $reviewLines[-1] -eq '') { $reviewLines.RemoveAt($reviewLines.Count - 1) }
    [pscustomobject]@{ Sections = $sections.ToArray(); ReviewLines = $reviewLines.ToArray() }
}

# The sections of the pages of the versions before the one of <guide>, in its folder, the newest page first. A change
# that also shipped in a patch release of an earlier version has its section there (docs/README.md).
function Read-EarlierGuides([string]$guide, [string]$repo) {
    if (-not $guide) { return @() }
    $folder = Split-Path -LiteralPath $guide
    $version = $null
    if (-not $folder -or -not (Test-Path -LiteralPath $folder) -or -not [version]::TryParse([IO.Path]::GetFileNameWithoutExtension($guide), [ref]$version)) { return @() }
    $pages = foreach ($file in Get-ChildItem -LiteralPath $folder -Filter '*.md') {
        $v = $null
        if ([version]::TryParse($file.BaseName, [ref]$v) -and $v -lt $version) { [pscustomobject]@{ Version = $v; File = $file } }
    }
    foreach ($page in $pages | Sort-Object Version -Descending) {
        (Read-Guide $page.File.FullName $repo "$GuideSiteUrl/$($page.File.BaseName).html").Sections
    }
}

# The intro of the list, which counts its entries: Deploy counts them again when it adds one.
$BreakingIntroPattern = '^\d+ changes? of this release may need a change in your project\.'
function Format-ChangeCount([int]$count) { "$count $(if ($count -eq 1) { 'change' } else { 'changes' })" }
function Get-BreakingIntro([int]$count, [string]$version, [string]$guideUrl) {
    "$(Format-ChangeCount $count) of this release may need a change in your project. The [Stride $version upgrade guide]($guideUrl#$(Get-Anchor $ReviewHeading)) says what to check for each:"
}

# An entry of the list: the area of the section in bold when the guide groups its sections by area, the section
# linked (in bold without an area), its lead, and the given pull requests.
function Format-BreakingEntry($section, [string]$repo, [string[]]$prs) {
    $lead = Get-Lead $section.Text.ToString()
    $links = ($prs | ForEach-Object { "[#$_]($(Get-PrUrl $repo $_))" }) -join ', '
    $link = "[$($section.Title)]($($section.Url)#$($section.Anchor))"
    $head = if ($section.Area) { "**$($section.Area):** $link" } else { "**$link**" }
    "- $head$(if ($lead) { ": $lead" }) ($links)"
}
# An entry, either form: its link is the first group.
$BreakingEntryPattern = '^- \*\*(?:[^*\[\]]+:\*\* )?(\[[^\]]*\]\([^)\s]+\))'

# The line after the list about the upgrade steps of the release, given in the order of the guide: how many, the first
# one (its title is an imperative, so it follows a colon), and where they are. "also" when the list has entries before it.
$StepsLinePattern = '^The project upgrade (also )?makes \d+ changes? for you'
function Get-StepsLine([object[]]$steps, [string]$guideUrl, [bool]$also) {
    $title = ($steps[0].Title -replace '^\S+-\d+\.\d+\.\d+(\.\d+)?-[A-Z]\d+\s+', '').TrimEnd('.')
    if ($title -cmatch '^\p{Lu}\p{Ll}') { $title = $title.Substring(0, 1).ToLowerInvariant() + $title.Substring(1) }
    $guide = "[upgrade guide]($guideUrl#$(Get-Anchor $StepsHeading))"
    $what = if ($steps.Count -eq 1) { "1 change for you: $title. Game Studio lists it in ``upgrade-report.md``; the $guide describes it." }
    else { "$($steps.Count) changes for you, for example: $title. Game Studio lists them in ``upgrade-report.md``; the $guide describes each." }
    "The project upgrade $(if ($also) { 'also ' })makes $what"
}

# The CAUTION block, one bullet per change, each with the links of its pull requests.
function Format-Caution([string[]]$bullets) {
    '> [!CAUTION]'
    "> $CautionMarker"
    "> **Not in the upgrade guide yet** (Deploy won't publish until it is):"
    '>'
    foreach ($b in $bullets) { "> $b" }
}
