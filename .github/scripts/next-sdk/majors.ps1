# Lists the .NET majors newer than the SDK that global.json pins, from Microsoft's release index: "11" for a released
# major, "12-preview" for one in preview or release candidate. End-of-life majors are left out.
# Writes the list as JSON to the `sdks` output of the step and a table to the step summary.
param(
    [string]$GlobalJson = 'global.json',
    # A file or URL of releases-index.json
    [string]$Index = 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json'
)

$ErrorActionPreference = 'Stop'

# ConvertFrom-Json skips the comments of global.json
$pin = [version](Get-Content $GlobalJson -Raw | ConvertFrom-Json).sdk.version
$channels = if (Test-Path $Index) {
    Get-Content $Index -Raw | ConvertFrom-Json
} else {
    Invoke-RestMethod $Index -MaximumRetryCount 3 -RetryIntervalSec 10
}

$rows = foreach ($channel in $channels.'releases-index') {
    $major = ([version]$channel.'channel-version').Major
    if ($major -le $pin.Major -or $channel.'support-phase' -eq 'eol' -or -not $channel.'latest-sdk') {
        continue
    }
    $preview = $channel.'support-phase' -in 'preview', 'go-live'
    [pscustomobject]@{
        Sdk = if ($preview) { "$major-preview" } else { "$major" }
        Major = $major
        Phase = $channel.'support-phase'
        LatestSdk = $channel.'latest-sdk'
    }
}
$rows = @($rows | Sort-Object Major)

$json = ConvertTo-Json -Compress -InputObject @($rows | ForEach-Object Sdk)
Write-Host "Pinned SDK $pin, newer majors: $json"
if ($env:GITHUB_OUTPUT) {
    "sdks=$json" >> $env:GITHUB_OUTPUT
}
if ($env:GITHUB_STEP_SUMMARY) {
    $summary = @("### .NET majors newer than the pinned SDK $pin", '')
    if ($rows.Count -eq 0) {
        $summary += 'None: no job runs.'
    } else {
        $summary += '| Leg | Phase | Newest SDK |', '| --- | --- | --- |'
        $summary += $rows | ForEach-Object { "| $($_.Sdk) | $($_.Phase) | $($_.LatestSdk) |" }
    }
    $summary -join "`n" >> $env:GITHUB_STEP_SUMMARY
}
