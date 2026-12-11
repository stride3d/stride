# upgrade-guide.ps1 <guide> <guide-url> <repo> <bullets> <outdir>
#
# Ties the breaking changes of the release notes to the upgrade guide of their version
# (docs/upgrade/X.Y.md, published as en/upgrade/X.Y.md). The model puts each breaking change
# under one of two subheadings: "#### 🔍 Needs your review" when no upgrade step makes it,
# "#### 🔄 Handled by the project upgrade" when one does. In <bullets>, this script:
#   - adds the note under each subheading, with its link to the guide;
#   - links the bold label of each bullet of "Needs your review" to the section of the guide's
#     "## Needs your review" that cites one of its pull requests (each section ends with the links of
#     its pull requests), or else that has the label as its title.
# <guide> may not exist (no guide page yet), and <guide-url> is then empty: the notes have no link.
# Writes, in <outdir>:
#   review-section.md  the guide's "## Needs your review" as it is, or its heading and introduction
#                      when the guide has none, for the draft of the missing sections;
#   review-missing.md  the bullets of "Needs your review" that no section of the guide cites;
#   guide-comments.md  hidden comments for the release body: those bullets, and the sections that
#                      no bullet cites.
# Prints a summary line.
param(
    [Parameter(Mandatory)][AllowEmptyString()][string]$Guide,
    [Parameter(Mandatory)][AllowEmptyString()][string]$GuideUrl,
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$Bullets,
    [Parameter(Mandatory)][string]$OutDir
)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)

$reviewHeading = 'Needs your review'
$stepsHeading = 'Upgrade steps'
$reviewIntro = 'Most of these changes only matter if you use the API or feature they name. A removed API shows up as a build error. A change that gives no error says what to check.'

# The anchor docfx gives a heading: lowercase, without punctuation, spaces as dashes.
function Get-Anchor([string]$title) {
    (($title.ToLowerInvariant() -replace '`', '') -replace '[^\p{L}\p{Nd} _-]', '') -replace ' ', '-'
}

function Get-PullRequests([string]$text) {
    [regex]::Matches($text, "github\.com/$([regex]::Escape($Repo))/pull/(\d+)") | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique
}

# The guide: its "## Needs your review" lines, and the sections under it.
$guideExists = $Guide -and (Test-Path -LiteralPath $Guide)
$version = [IO.Path]::GetFileNameWithoutExtension($Guide)
$guideName = if ($version) { "docs/upgrade/$version.md" } else { 'the upgrade guide' }
$reviewLines = [Collections.Generic.List[string]]::new()
$sections = [Collections.Generic.List[object]]::new()
$hasSteps = $false
if ($guideExists) {
    $h2 = ''
    $fence = $false
    foreach ($line in [IO.File]::ReadAllText($Guide, $utf8).Replace("`r", '').Split("`n")) {
        if ($line -match '^\s*(```|~~~)') { $fence = -not $fence }
        if (-not $fence -and $line -match '^## (.+?)\s*$') {
            $h2 = $Matches[1]
            if ($h2 -eq $stepsHeading) { $hasSteps = $true }
        }
        if ($h2 -ne $reviewHeading) { continue }
        $reviewLines.Add($line)
        if (-not $fence -and $line -match '^### (.+?)\s*$') {
            $sections.Add([pscustomobject]@{ Title = $Matches[1]; Anchor = Get-Anchor $Matches[1]; Text = [Text.StringBuilder]::new(); Cited = $false })
        }
        elseif ($sections.Count) { [void]$sections[-1].Text.AppendLine($line) }
    }
}
foreach ($s in $sections) { $s | Add-Member PullRequests @(Get-PullRequests $s.Text.ToString()) }
while ($reviewLines.Count -and $reviewLines[-1] -eq '') { $reviewLines.RemoveAt($reviewLines.Count - 1) }
$reviewSection = if ($reviewLines.Count) { $reviewLines -join "`n" } else { "## $reviewHeading`n`n$reviewIntro" }
[IO.File]::WriteAllText((Join-Path $OutDir 'review-section.md'), "$reviewSection`n", $utf8)

# The notes under the two subheadings. Without the heading they point to, a link goes to the top
# of the page.
$reviewLink = ''
$stepsLink = ''
if ($GuideUrl) {
    $reviewLink = " The [upgrade guide]($GuideUrl$(if ($reviewLines.Count) { "#$(Get-Anchor $reviewHeading)" })) explains what to do for each."
    $stepsLink = ": the [Stride $version upgrade guide]($GuideUrl$(if ($hasSteps) { "#$(Get-Anchor $stepsHeading)" })) describes each step"
}
$reviewNote = "> Most of these only matter if you use the API or feature they name: removed APIs show up as build errors. Those that change behavior without an error say what to check.$reviewLink"
$stepsNote = "> These are applied when you upgrade a project in Game Studio or with ``stride upgrade``. For a project that doesn't go through the upgrade, such as one where you bump package versions by hand or one outside the solution you upgrade, make the same changes yourself$stepsLink."

$out = [Collections.Generic.List[string]]::new()
$missing = [Collections.Generic.List[string]]::new()
$missingNames = [Collections.Generic.List[string]]::new()
$reviewCount = 0
$linked = 0
$h4 = ''
$skipBlank = $false
foreach ($line in [IO.File]::ReadAllText($Bullets, $utf8).Replace("`r", '').TrimEnd("`n").Split("`n")) {
    if ($skipBlank -and $line -eq '') { continue }
    $skipBlank = $false
    if ($line -match '^#{1,4} ') {
        $h4 = if ($line -match '^#### .*\bNeeds your review\b') { 'review' } elseif ($line -match '^#### .*\bHandled by the project upgrade\b') { 'steps' } else { '' }
        $out.Add($line)
        if ($h4) { $out.Add(''); $out.Add($(if ($h4 -eq 'review') { $reviewNote } else { $stepsNote })); $out.Add(''); $skipBlank = $true }
        continue
    }
    if ($h4 -eq 'review' -and $line -match '^- ') {
        $reviewCount++
        $prs = @(Get-PullRequests $line)
        $label = if ($line -match '^- \*\*(.+?):?\*\*') { $Matches[1] } else { '' }
        # A section that cites one of the bullet's pull requests, else one titled as the bullet's label.
        $section = $sections | Where-Object { $_.PullRequests | Where-Object { $prs -contains $_ } } | Select-Object -First 1
        if (-not $section -and $label) { $section = $sections | Where-Object Title -EQ $label | Select-Object -First 1 }
        if ($section) {
            $section.Cited = $true
            if ($GuideUrl) {
                # The bold label becomes the link; a bullet without one gets it at the end.
                $sectionUrl = "$GuideUrl#$($section.Anchor)"
                $line = if ($line -match '^- \*\*(.+?)(:?)\*\*') { "- **[$($Matches[1])]($sectionUrl)$($Matches[2])**" + $line.Substring($Matches[0].Length) } else { "$line ([guide]($sectionUrl))" }
                $linked++
            }
        }
        else {
            $missing.Add($line)
            $name = if ($label) { $label } else { ($line.Substring(2) -split '[:.]')[0] }
            $missingNames.Add("$name ($(($prs | ForEach-Object { "#$_" }) -join ', '))")
        }
    }
    $out.Add($line)
}
[IO.File]::WriteAllText($Bullets, ($out -join "`n") + "`n", $utf8)
[IO.File]::WriteAllText((Join-Path $OutDir 'review-missing.md'), $(if ($missing.Count) { ($missing -join "`n") + "`n" } else { '' }), $utf8)

$comments = [Collections.Generic.List[string]]::new()
if ($missing.Count) {
    $comments.Add("<!-- Needs your review, without a section in $guideName (the upgrade-guide-needs-your-review artifact drafts them): $($missingNames -join '; ') -->")
}
$uncited = @($sections | Where-Object { -not $_.Cited } | ForEach-Object { "#$($_.Anchor)" })
if ($reviewCount -and $uncited.Count) {
    $comments.Add("<!-- Sections of $guideName that no bullet of Needs your review cites: $($uncited -join ', ') -->")
}
[IO.File]::WriteAllText((Join-Path $OutDir 'guide-comments.md'), $(if ($comments.Count) { ($comments -join "`n") + "`n" } else { '' }), $utf8)

"Upgrade guide $(if ($guideExists) { $guideName } else { 'none' }): $reviewCount bullets need a review, $linked linked to a section, $($missing.Count) without one; $($sections.Count) sections, $($uncited.Count) cited by no bullet."
