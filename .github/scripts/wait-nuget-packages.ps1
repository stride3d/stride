# Waits until nuget.org serves pushed packages to restores and `dotnet tool install`: until the version of each one is in
# the package's flat container index, which nuget.org updates once it has validated the package. That usually takes
# several minutes after the push, more for large packages. Fails when a package is still missing after the timeout.
param(
    [Parameter(Mandatory, Position = 0)][string[]]$Packages,  # .nupkg files
    [int]$TimeoutMinutes = 60
)

Add-Type -AssemblyName System.IO.Compression.FileSystem

$pending = [System.Collections.Generic.List[object]]::new()
foreach ($path in $Packages) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path $path).Path)
    try {
        $entry = $zip.Entries | Where-Object { $_.FullName -notmatch '/' -and $_.Name -like '*.nuspec' } | Select-Object -First 1
        $reader = New-Object System.IO.StreamReader($entry.Open())
        $nuspec = [xml]$reader.ReadToEnd()
        $reader.Dispose()
        $pending.Add([pscustomobject]@{
            Id = $nuspec.SelectSingleNode("//*[local-name()='metadata']/*[local-name()='id']").InnerText
            # The index lists versions without their build metadata (+g<sha>).
            Version = ($nuspec.SelectSingleNode("//*[local-name()='metadata']/*[local-name()='version']").InnerText -replace '\+.*$', '')
        })
    }
    finally { $zip.Dispose() }
}

echo "Waiting for nuget.org to serve $($pending.Count) package(s): checking every 30 s, up to $TimeoutMinutes minutes."
$watch = [Diagnostics.Stopwatch]::StartNew()
$report = 5
while ($true) {
    foreach ($package in @($pending)) {
        try { $versions = (Invoke-RestMethod "https://api.nuget.org/v3-flatcontainer/$($package.Id.ToLowerInvariant())/index.json").versions }
        catch { $versions = @() }  # 404 until the first version of a package is served
        if ($versions -contains $package.Version) {
            echo "$($package.Id) $($package.Version) is on nuget.org after $([int]$watch.Elapsed.TotalSeconds) s"
            [void]$pending.Remove($package)
        }
    }
    if ($pending.Count -eq 0) { exit 0 }
    if ($watch.Elapsed.TotalMinutes -ge $TimeoutMinutes) {
        echo "::error::Still not on nuget.org after $TimeoutMinutes minutes: $(($pending | ForEach-Object { "$($_.Id) $($_.Version)" }) -join ', '). Re-run this job once nuget.org serves them: its pushes skip the packages already there."
        exit 1
    }
    if ($watch.Elapsed.TotalMinutes -ge $report) {
        echo "Still waiting after $report min for $($pending.Count) package(s): $(($pending | Select-Object -First 5 | ForEach-Object { $_.Id }) -join ', ')"
        $report += 5
    }
    Start-Sleep 30
}
