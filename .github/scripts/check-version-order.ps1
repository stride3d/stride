# Refuses a release below one already made on its line, from the repo root. See docs/build/versioning.md.
# A version on nuget.org can't be taken back, and each release bumps Patch afterwards, so this only happens when that bump
# failed or after a wrong edit: 4.5.8-beta after 4.5.8. Lines are compared on their own, as 4.4.x still ships after 4.5.0.
# A fork's release is also compared with the fork's others of the same number by its counter (4.5.8-mystudio.7 after
# 4.5.8-mystudio.6).
# A product with versions of its own (the VS package) passes its tag prefix and where its version is bumped.
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$TagPrefix = 'releases/',
    [string]$BumpHint = 'Bump Patch (DistributionCounter in a fork) in SharedAssemblyInfo.cs: the bump after that release may have failed.'
)

# A re-run on its own tag completes a partial deploy.
if (git tag --points-at HEAD --list "$TagPrefix$Version") { exit 0 }

$number = [version](($Version -split '-')[0])
$blocking = @(foreach ($tag in git tag --list "$TagPrefix$($number.Major).$($number.Minor).*") {
    $released = $tag.Substring($TagPrefix.Length)
    $releasedNumber = [version](($released -split '-')[0])
    # The labels of one number aren't compared: only stable sorts above them for sure.
    if ($releasedNumber -gt $number -or ($releasedNumber -eq $number -and $released -notmatch '-' -and $Version -match '-')) { $released }
})

# A fork's release (4.5.8-mystudio.7) also comes after the fork's releases of the same number: its counter is higher. On
# another number the counter may start again, as the number sorts first.
if ($Version -match '^(?<number>[^-]+)-(?<name>[a-z][a-z0-9]*)\.(?<counter>[1-9][0-9]*)(\.|$)') {
    $forkNumber = $Matches.number
    $name = $Matches.name
    $counter = [int]$Matches.counter
    $blocking += @(foreach ($tag in git tag --list "$TagPrefix$forkNumber-$name.*") {
        $released = $tag.Substring($TagPrefix.Length)
        if ($released -match "^[^-]+-$name\.(?<counter>[0-9]+)(\.|$)" -and [int]$Matches.counter -ge $counter) { $released }
    })
}

if ($blocking.Count -gt 0) {
    echo "::error::Version $Version sorts below the released $($blocking -join ', '). $BumpHint"
    exit 1
}
