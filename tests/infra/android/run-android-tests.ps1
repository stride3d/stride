#!/usr/bin/env pwsh
# Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
# Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#
# Drives a deployed Stride test APK on a connected Android device/emulator:
#   1. (optional) cold-boot an emulator with -gpu swiftshader_indirect
#   2. (optional) adb install -r the APK
#   3. push gold images (and the -CacheDir effect cache) into the app's internal files dir
#   4. launch MainActivity with --es xunit_command run (App.HeadlessMode path)
#   5. wait for process exit
#   6. pull tests/local/ (TRX + generated images) and the effect cache back to host
#   7. exit non-zero if any test failed (parsed from the TRX), or if the run didn't reach its end
#      (timeout or crash: the runner writes tests/local/run-end.txt after its last suite)
#
# Works on Windows, Linux, and macOS via PowerShell Core (pwsh).

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,                # Android package id (e.g. stride.engine.tests)
    [Parameter(Mandatory)][string]$Suite,                  # Test suite / assembly name (e.g. Stride.UI.Tests).
                                                           # Required because casing/acronyms (UI, 10_0) can't be auto-recovered from $Package.
    [string]$Apk,                                          # APK to install; skip if already deployed
    [string]$RepoRoot,                                     # Stride repo root; auto-discovered from script dir
    [string]$GoldDir,                                      # Override gold push source; defaults to <RepoRoot>/tests/baselines/<Suite>
    [string]$ResultsDir,                                   # Override result pull dest; defaults to <RepoRoot>/tests/local
    [string]$CacheDir,                                     # Host copy of the app's cache folder (its compiled effects): pushed after the install, pulled back after the run
    [string]$Avd,                                          # AVD name to boot if no device is connected
    [string]$Serial,                                       # adb -s target. When -Avd is used, derived from -Port.
    [int]$Port,                                            # emulator console port for cold-boot via -Avd (even; required with -Avd).
    [int]$TimeoutSeconds = 900,                            # max wait for tests to finish (15 min: combined suite finishes well under this on healthy emulator)
    [int]$ConnectTimeoutSeconds = 60,                      # max wait for adb connect + device online (near-instant vs a live emulator; generous headroom for adb cold-start / relay)
    [int]$BootTimeoutSeconds = 300,                        # max wait for sys.boot_completed (only relevant when we cold-boot)
    [int]$StartupTimeoutSeconds = 120,                     # fast-fail: if `am start` never produces a visible pid (broken emulator/GPU), abort before the full TimeoutSeconds wait
    [int]$InactivityTimeoutSeconds = 300,                  # fast-fail: kill if the logcat capture sees no new bytes for this long (test hung — GPU lockup, native crash with no exit, etc.)
    [int]$AdbTimeoutSeconds = 300,                         # max time of one adb call (an APK install is the longest); a hung emulator otherwise blocks adb forever
    [switch]$KeepEmulator,                                 # don't kill the emulator we started
    [switch]$StreamLogcat,                                 # also tee Stride-tag logcat to console (local interactive use)
    [string]$Filter,                                       # optional vstest --filter expr passed on to the on-device runner
    [int]$Repeat = 1                                       # rerun the filtered set up to N times (stop on first fail)
)
if ($Avd -and -not $Port) { throw "-Avd requires -Port (even, e.g. 5556)." }

# 'Continue' (not Stop): Windows PowerShell 5.1 wraps each native-command stderr line as a
# NativeCommandError ErrorRecord, which under 'Stop' terminates the script even when the
# command exit code is 0 (e.g. adb pull writes its "1 file pulled" progress to stderr). The
# script relies on explicit `throw` for genuine failures; native exit codes are checked at
# install + pull sites below.
$ErrorActionPreference = 'Continue'

# $IsWindows/$IsMacOS/$IsLinux are PS 6+ only; backfill for Windows PowerShell 5.1.
if ($null -eq $IsWindows) {
    $script:IsWindows = $env:OS -eq 'Windows_NT'
    $script:IsMacOS = $false
    $script:IsLinux = -not $script:IsWindows
}

# Repo root discovery: walk up from $PSScriptRoot looking for Stride.slnx (same convention
# GameTestBase.FindStrideSolutionRootDirectory uses on desktop). Only required when -ResultsDir
# (or -GoldDir, if pushing gold) isn't provided explicitly; CI artifact-extraction flows pass
# both paths and skip the walk-up entirely.
function Find-RepoRoot {
    $dir = $PSScriptRoot
    while ($dir) {
        if (Test-Path (Join-Path $dir 'Stride.slnx')) { return $dir }
        $parent = Split-Path -Parent $dir
        if ($parent -eq $dir) { break }
        $dir = $parent
    }
    return $null
}
if (-not $RepoRoot) { $RepoRoot = Find-RepoRoot }
if (-not $ResultsDir) {
    if (-not $RepoRoot) { throw "ResultsDir not provided and RepoRoot couldn't be auto-discovered (no Stride.slnx found walking up from $PSScriptRoot). Pass -ResultsDir or -RepoRoot." }
    $ResultsDir = Join-Path $RepoRoot "tests/local"
}
# Inner-suite discovery for multi-suite hosts (Stride.Tests.Combined): scan the APK's build dir
# for *.Tests*.dll. Each one keys gold lookup by Assembly.GetName().Name at runtime, so we push
# <RepoRoot>/tests/baselines/<DllName>/ for each. Single-suite APKs surface their own *.Tests.dll alongside,
# so the discovery list collapses to one and behavior matches the pre-Combined flow.
# `*.Tests*` (not `*.Tests.dll`) so suffixed variants like Stride.Graphics.Tests.10_0.dll match.
$innerSuites = @()
if ($Apk -and (Test-Path $Apk)) {
    $apkDir = Split-Path -Parent $Apk
    $innerSuites = Get-ChildItem -Path $apkDir -Filter '*.dll' -ErrorAction SilentlyContinue |
        Where-Object { $_.BaseName -like '*.Tests*' } |
        ForEach-Object { $_.BaseName } |
        Sort-Object -Unique
}
if ($innerSuites.Count -eq 0) { $innerSuites = @($Suite) }
# $GoldDir override applies only to $Suite (back-compat with single-suite callers).
if (-not $PSBoundParameters.ContainsKey('GoldDir') -and $RepoRoot) {
    $candidate = Join-Path $RepoRoot "tests/baselines/$Suite"
    if (Test-Path $candidate) { $GoldDir = $candidate }
}
Write-Host "Suite:    $Suite"
Write-Host "Inner:    $($innerSuites -join ', ')"
Write-Host "Repo:     $(if ($RepoRoot) { $RepoRoot } else { '<not in repo>' })"
Write-Host "Gold:     $(if ($GoldDir) { $GoldDir } else { '<none>' })"
Write-Host "Results:  $ResultsDir"

function Find-FirstExisting {
    param([string[]]$Paths)
    foreach ($p in $Paths) { if ($p -and (Test-Path $p)) { return $p } }
    return $null
}

function Get-SdkRoot {
    foreach ($name in @('ANDROID_SDK_ROOT', 'ANDROID_HOME')) {
        $v = [Environment]::GetEnvironmentVariable($name)
        if ($v) { return $v }
    }
    return $null
}

function Resolve-Adb {
    $exe = if ($IsWindows) { 'adb.exe' } else { 'adb' }
    $sdkRoot = Get-SdkRoot
    $candidates = @()
    if ($sdkRoot) { $candidates += (Join-Path $sdkRoot "platform-tools/$exe") }
    if ($IsWindows) {
        $candidates += @(
            (Join-Path $env:LOCALAPPDATA "Android\Sdk\platform-tools\$exe"),
            (Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) "Android\android-sdk\platform-tools\$exe"),
            (Join-Path $env:ProgramFiles "Android\android-sdk\platform-tools\$exe"))
    } elseif ($IsMacOS) {
        $candidates += "$HOME/Library/Android/sdk/platform-tools/adb"
    } else {
        $candidates += "$HOME/Android/Sdk/platform-tools/adb"
    }
    $hit = Find-FirstExisting $candidates
    if ($hit) { return $hit }
    $cmd = Get-Command adb -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "adb not found. Set ANDROID_SDK_ROOT or install Android platform-tools."
}

$adb = Resolve-Adb
Write-Host "adb: $adb"

# Git Bash's tar (Cygwin/MSYS) on PATH treats `C:\...` as a network host and fails; prefer
# Windows' native System32\tar.exe (Win10 1803+), which handles Windows paths.
$tar = if ($IsWindows -and (Test-Path "$env:SystemRoot\System32\tar.exe")) { "$env:SystemRoot\System32\tar.exe" } else { 'tar' }

# 1. Resolve target serial; cold-boot via start-emulator.ps1 if -Avd was provided.
# We use "127.0.0.1:<adbPort>" as the serial and adb-connect explicitly — adb's auto-discovery
# can miss emulators when a relay (e.g. WSL) is forwarding the low ports.
$startedEmulator = $false
if (-not $Serial -and $Port) { $Serial = "127.0.0.1:$($Port + 1)" }
$devicesRaw = & $adb devices
$haveSerial = $Serial -and ($devicesRaw | Select-String -Pattern "^$([regex]::Escape($Serial))\s+device$" -Quiet)
if (-not $haveSerial) {
    if (-not $Avd) {
        # @(...) forces an array: a single match would otherwise unwrap to a string, and
        # $online[0] would index into it and yield the first character (e.g. 'e').
        $online = @($devicesRaw | Select-String -Pattern '^(\S+)\s+device$' | ForEach-Object { $_.Matches[0].Groups[1].Value })
        if ($online.Count -eq 1) { $Serial = $online[0] }
        elseif ($online.Count -gt 1) { throw "Multiple devices attached ($($online -join ', ')); pass -Serial." }
        else { throw "No device connected. Pass -Avd <name> + -Port to cold-boot, or -Serial." }
    } else {
        $startEmu = Join-Path $PSScriptRoot 'start-emulator.ps1'
        $pwshExe = if (Get-Command pwsh -ErrorAction SilentlyContinue) { 'pwsh' } else { 'powershell' }
        Write-Host "Launching emulator (AVD '$Avd', port $Port)..."
        $proc = Start-Process $pwshExe -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $startEmu, '-Avd', $Avd, '-Port', $Port) -PassThru
        $startedEmulator = $true
        Write-Host "start-emulator PID: $($proc.Id), Serial: $Serial"
    }
}
Write-Host "Target serial: $Serial"

# Runs adb against $Serial like a native command: stdout lines are the output, stderr lines go to the
# error stream and $LASTEXITCODE is set. An emulator that hangs without exiting stays 'device' for the
# adb server and keeps every call waiting, so each call has a deadline. After one call misses it, the
# device counts as lost and the next calls fail at once.
$script:adbLost = $false
function Invoke-Adb {
    $command = "adb $($args -join ' ')"
    if ($script:adbLost) {
        $global:LASTEXITCODE = -1
        Write-Error "$command`: skipped, the device stopped answering"
        return
    }
    $psi = New-Object Diagnostics.ProcessStartInfo $adb
    # Windows quoting rules, which .NET also uses to split Arguments on Linux and macOS.
    $psi.Arguments = (@('-s', $Serial) + $args | ForEach-Object {
        $a = "$_"
        if ($a -and $a -notmatch '[\s"]') { $a }
        else { '"' + (($a -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' }
    }) -join ' '
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $p = [Diagnostics.Process]::Start($psi)
    $p.StandardInput.Close()
    $stdout = $p.StandardOutput.ReadToEndAsync()
    $stderr = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit($AdbTimeoutSeconds * 1000)) {
        try { $p.Kill() } catch { }
        $script:adbLost = $true
        $global:LASTEXITCODE = -1
        Write-Warning "$command did not finish within $AdbTimeoutSeconds seconds: the device stopped answering (emulator hung?). The next adb calls are skipped."
        return
    }
    $global:LASTEXITCODE = $p.ExitCode
    # Bounded: a process adb started (its server) could still hold the pipes.
    if ($stdout.Wait(5000) -and $stdout.Result) { $stdout.Result.TrimEnd("`r", "`n") -split '\r?\n' }
    if ($stderr.Wait(5000) -and $stderr.Result) {
        $stderr.Result.TrimEnd("`r", "`n") -split '\r?\n' | ForEach-Object { Write-Error $_ }
    }
}

# Copies between the host and a folder of the app's internal storage (a path relative to its data dir,
# such as files/cache). targetSdk 30+ scoped storage blocks app writes through the FUSE-bound external
# path, so we bridge adb-shell uid <-> app uid: a tar file in /data/local/tmp, read or written by run-as.
function Copy-ToApp([string]$Source, [string]$Target) {
    $localTar = [IO.Path]::GetTempFileName()
    try {
        & $tar c -C $Source -f $localTar . 2>$null
        Invoke-Adb push $localTar "/data/local/tmp/$Package-push.tar" 2>$null | Out-Null
        Invoke-Adb shell "run-as $Package mkdir -p $Target" 2>$null | Out-Null
        Invoke-Adb shell "cat /data/local/tmp/$Package-push.tar | run-as $Package tar x -C $Target" 2>$null | Out-Null
        Invoke-Adb shell "rm /data/local/tmp/$Package-push.tar" 2>$null | Out-Null
    } finally {
        Remove-Item $localTar -ErrorAction SilentlyContinue
    }
}
# Throws when a step fails, with what adb said.
function Copy-FromApp([string]$Source, [string]$Target) {
    $localTar = [IO.Path]::GetTempFileName()
    try {
        # The inner run-as streams the tarball through stdout; a missing folder gives an empty
        # tarball, so the pipe doesn't break.
        $steps = @(
            @('shell', "run-as $Package sh -c 'cd $Source 2>/dev/null && tar c . || tar c -T /dev/null' > /data/local/tmp/$Package-pull.tar"),
            @('pull', "/data/local/tmp/$Package-pull.tar", $localTar),
            @('shell', "rm /data/local/tmp/$Package-pull.tar"))
        foreach ($step in $steps) {
            $out = Invoke-Adb @step 2>&1
            if ($LASTEXITCODE -ne 0) { throw "adb $($step -join ' ') failed ($LASTEXITCODE): $out" }
        }
        $out = & $tar x -C $Target -f $localTar 2>&1
        if ($LASTEXITCODE -ne 0) { throw "tar x of $Source failed ($LASTEXITCODE): $out" }
    } finally {
        Remove-Item $localTar -ErrorAction SilentlyContinue
    }
}

# Connecting + coming online are near-instant against a live adb port, so they get their own
# short deadline ($ConnectTimeoutSeconds) — a failure here means the emulator/relay is broken,
# and it should fail fast rather than burn the long test-execution timeout.
$connectDeadline = (Get-Date).AddSeconds($ConnectTimeoutSeconds)
# adb connect only applies to TCP (host:port) serials — cold-boot or a relay (e.g. WSL)
# forwarding the adb port. A USB/native serial like "emulator-5554" is already attached and
# `adb connect emulator-5554` prints nothing (not "connected to"), so the retry loop would
# spin forever. Skip connect when the device is already a 'device', and never try to connect
# a non-host:port serial.
$alreadyAttached = (& $adb devices) | Select-String -Pattern "^$([regex]::Escape($Serial))\s+device$" -Quiet
if (-not $alreadyAttached -and $Serial -match ':') {
    Write-Host "Connecting to $Serial..."
    while ((Get-Date) -lt $connectDeadline) {
        $out = & $adb connect $Serial 2>&1
        if ($out -match 'connected to' -or $out -match 'already connected') { break }
        Start-Sleep -Seconds 1
    }
}
Write-Host "Waiting for $Serial to come online..."
while ((Get-Date) -lt $connectDeadline) {
    $line = (& $adb devices) | Select-String -Pattern "^$([regex]::Escape($Serial))\s+device$"
    if ($line) { break }
    Start-Sleep -Seconds 3
}
if (-not ((& $adb devices) | Select-String -Pattern "^$([regex]::Escape($Serial))\s+device$" -Quiet)) {
    throw "Device $Serial did not come online within $ConnectTimeoutSeconds seconds."
}
Write-Host "Waiting for boot..."
$bootDeadline = (Get-Date).AddSeconds($BootTimeoutSeconds)
while ((Get-Date) -lt $bootDeadline) {
    $boot = (Invoke-Adb shell getprop sys.boot_completed 2>$null) -replace '\s', ''
    if ($boot -eq '1') { break }
    Start-Sleep -Seconds 3
}
$finalBoot = (Invoke-Adb shell getprop sys.boot_completed 2>$null) -replace '\s', ''
if ($finalBoot -ne '1') {
    throw "Device $Serial did not finish booting within $BootTimeoutSeconds seconds."
}
Write-Host "Boot complete."

# 2. Optional APK install
if ($Apk) {
    if (-not (Test-Path $Apk)) { throw "APK not found: $Apk" }
    Write-Host "Installing $Apk..."
    # adb install writes progress + the "Failure [...]" line to stdout; capture and surface it.
    $installOut = Invoke-Adb install -r $Apk 2>&1
    $installOut | Where-Object { $_ } | ForEach-Object { Write-Host "  $_" }
    if ($LASTEXITCODE -ne 0 -or ($installOut -match 'Failure \[')) {
        throw "adb install failed: $installOut"
    }
}

# 3+4. Push gold images per inner suite into the app's internal FilesDir
# (/data/user/0/<pkg>/files/tests/baselines/<SuiteName>/). Multi-suite hosts (Combined) push one dir
# per inner suite, keyed by AssemblyName (matching GameTestBase's Assembly.GetName().Name gold lookup).
# Wipe each device gold dir before pushing so it mirrors the host: a gold file deleted on
# the host (e.g. a stale primary that's been promoted away) must also disappear from the
# device, otherwise the on-device framework still finds it as "primary" and ignores fallbacks.
foreach ($s in $innerSuites) {
    $src = if ($s -eq $Suite -and $GoldDir) { $GoldDir }
           elseif ($RepoRoot) { Join-Path $RepoRoot "tests/baselines/$s" }
           else { $null }
    if (-not $src -or -not (Test-Path $src)) { continue }
    Write-Host "Pushing gold $src/* -> files/tests/baselines/$s/ on device (cleared first)"
    Invoke-Adb shell "run-as $Package rm -rf files/tests/baselines/$s" 2>$null | Out-Null
    Copy-ToApp $src "files/tests/baselines/$s"
}

# The app compiles the effects it doesn't find into its cache folder (files/cache). Starting it from
# the copy of an earlier run leaves only the effects of changed shaders to compile.
if ($CacheDir -and (Get-ChildItem $CacheDir -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1)) {
    Write-Host "Pushing effect cache $CacheDir -> files/cache"
    Copy-ToApp $CacheDir 'files/cache'
}

# 5. Resolve the launch activity
$resolved = (Invoke-Adb shell cmd package resolve-activity --brief $Package) -split "`n"
$activity = $resolved | Where-Object { $_ -match "^$Package/" } | Select-Object -First 1
if (-not $activity) { throw "Could not resolve launch activity for $Package" }
$activity = $activity.Trim()
Write-Host "Activity: $activity"

# Root adbd so native crash tombstones (/data/tombstones) can be listed and pulled after the run.
# Only userdebug images (google_apis) allow it; on others $canReadTombstones stays false.
$canReadTombstones = $false
$rootOut = Invoke-Adb root 2>&1
if ($rootOut -notmatch 'cannot run as root') {
    Invoke-Adb wait-for-device 2>$null | Out-Null
    $canReadTombstones = ((Invoke-Adb shell id -u 2>$null) -replace '\s', '') -eq '0'
}
if ($canReadTombstones) { Invoke-Adb shell "rm -f /data/tombstones/*" 2>$null | Out-Null }

# Clear log + previous TRX (in internal storage via run-as) so a stale file doesn't fool detection
Invoke-Adb shell "run-as $Package rm -rf files/tests/local" 2>$null | Out-Null
Invoke-Adb logcat -c 2>$null | Out-Null
Invoke-Adb logcat -b crash -c 2>$null | Out-Null

# Force-stop the package so a fresh OnCreate runs with our Intent extras (otherwise
# `am start` may resume an existing instance and skip Intent processing).
Invoke-Adb shell am force-stop $Package 2>$null | Out-Null

# From here on, every spawned child must be cleaned up on cancellation too — a workflow
# cancel sends SIGTERM to pwsh, and without an explicit `finally` the orphan `adb logcat`
# Start-Process children (parented to the adb server, not pwsh) keep the step's process
# group alive until the action's SIGKILL deadline.
$logcatProc = $null
$liveLogcatProc = $null
try {

# 6. Start logcat capture (full ring buffer; threadtime format aids triage).
# Write to ResultsDir's PARENT, not ResultsDir itself: step 8 (pre-pull) wipes ResultsDir/*
# and would unlink the file out from under the still-running adb-logcat child — the FD lives
# on but the captured bytes go to a freed inode, lost when the finally block kills it.
$parentDir = Split-Path -Parent $ResultsDir
if (-not (Test-Path $parentDir)) { New-Item -ItemType Directory -Force -Path $parentDir | Out-Null }
$logcatPath = Join-Path $parentDir "$Package.logcat.txt"
Write-Host "Logcat -> $logcatPath"
# -WindowStyle is Windows-only on pwsh 7.6+; errors on non-Windows. Splat conditionally so
# the same call works on every host pwsh supports.
$logcatArgs = @{
    FilePath               = $adb
    ArgumentList           = @('-s', $Serial, 'logcat', '-v', 'threadtime')
    RedirectStandardOutput = $logcatPath
    PassThru               = $true
}
if ($IsWindows) { $logcatArgs.WindowStyle = 'Hidden' }
$logcatProc = Start-Process @logcatArgs

# Optional: tee a filtered (Stride tag only) live stream to the host console so the user
# sees test-by-test progress without scrolling Android noise. The captured file above
# still contains the full ring buffer for post-mortem triage.
if ($StreamLogcat) {
    $liveLogcatArgs = @{
        FilePath               = $adb
        ArgumentList           = @('-s', $Serial, 'logcat', '-v', 'brief', 'Stride:V', '*:S')
        NoNewWindow            = $true
        PassThru               = $true
    }
    if ($IsWindows) { $liveLogcatArgs.WindowStyle = 'Hidden' }
    $liveLogcatProc = Start-Process @liveLogcatArgs
}

# 7. Launch with intent extras
# adb shell joins args with spaces and the device shell re-interprets them, so the filter
# is single-quoted for the device shell: an unquoted `|` (vstest OR) would silently truncate
# the expression into a device-side pipeline. Spaces still don't survive.
Write-Host "Launching with xunit_command=run$(if ($Filter) { " xunit_filter=$Filter" })..."
$amArgs = @('shell', 'am', 'start', '-W', '-n', $activity, '--es', 'xunit_command', 'run', '--ez', 'xunit_exit_on_complete', 'true')
if ($Filter) { $amArgs += @('--es', 'xunit_filter', "'$Filter'") }
if ($Repeat -gt 1) { $amArgs += @('--es', 'xunit_repeat', "$Repeat") }
if ($env:STRIDE_TESTS_FORCE_SAVE_IMAGE -eq '1') { $amArgs += @('--es', 'xunit_force_save_image', '1') }
Invoke-Adb @amArgs | Out-Null

# 8. Wait for process to exit (heuristic: pidof goes empty).
# Three guards: startup (process never appears), inactivity (the app produces no log lines —
# test hung after partial progress; on broken emulator GPU, Vulkan device creation blocks
# in-kernel and the app stays alive but silent), and total deadline. Filter by PID rather
# than total log volume — system processes log continuously and would mask a hung app.
Write-Host "Waiting for process to exit (startup<= ${StartupTimeoutSeconds}s, idle<= ${InactivityTimeoutSeconds}s, total<= ${TimeoutSeconds}s)..."
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$startupDeadline = (Get-Date).AddSeconds($StartupTimeoutSeconds)
$lastPid = $null
$pidLogcatPath = $null
$pidLogcatProc = $null
$lastPidLogcatSize = -1
$lastPidLogcatGrowth = Get-Date
$timedOut = $true
while ((Get-Date) -lt $deadline) {
    $procPid = (Invoke-Adb shell pidof $Package 2>$null) -replace '\s', ''
    if (-not $procPid) {
        if ($lastPid) { $timedOut = $false; break }   # we saw it running, now it's gone
        if ((Get-Date) -ge $startupDeadline) {
            throw "Process $Package never appeared within $StartupTimeoutSeconds seconds (emulator/GPU likely broken)."
        }
    } else {
        # First sighting: start a pid-filtered logcat alongside the full one so inactivity
        # tracks app activity, not device-wide chatter.
        if (-not $lastPid) {
            $pidLogcatPath = Join-Path $parentDir "$Package.pid$procPid.logcat.txt"
            $pidArgs = @{
                FilePath               = $adb
                ArgumentList           = @('-s', $Serial, 'logcat', '-v', 'threadtime', "--pid=$procPid")
                RedirectStandardOutput = $pidLogcatPath
                PassThru               = $true
            }
            if ($IsWindows) { $pidArgs.WindowStyle = 'Hidden' }
            $pidLogcatProc = Start-Process @pidArgs
            $lastPidLogcatGrowth = Get-Date
        }
        $lastPid = $procPid
        $size = if ($pidLogcatPath) { (Get-Item $pidLogcatPath -ErrorAction SilentlyContinue).Length } else { $null }
        if ($size -ne $null -and $size -gt $lastPidLogcatSize) {
            $lastPidLogcatSize = $size
            $lastPidLogcatGrowth = Get-Date
        } elseif (((Get-Date) - $lastPidLogcatGrowth).TotalSeconds -ge $InactivityTimeoutSeconds) {
            throw "Process $Package alive but produced no log output for $InactivityTimeoutSeconds seconds (likely hung in Vulkan init or similar; killing)."
        }
    }
    Start-Sleep -Seconds 3
}
if ($pidLogcatProc -and -not $pidLogcatProc.HasExited) { try { $pidLogcatProc.Kill() } catch { } }
if ($timedOut) {
    Write-Warning "Timed out waiting for $Package to exit; pulling whatever is available."
}
# pidof also comes back empty when the emulator died or stopped answering: then nothing can be pulled.
$state = if ($script:adbLost) { 'not answering' } else { "$(Invoke-Adb get-state 2>$null)".Trim() }
if ($state -ne 'device') {
    throw "Device $Serial is gone after the run ($(if ($state) { $state } else { 'not found' })): the emulator crashed or hung, and its output above may say why."
}

# 9. Pull TRX + generated images from device's files/tests/local/ into $ResultsDir.
# Each inner suite writes files/tests/local/<SuiteName>/<SuiteName>.trx (+ generated images);
# pulling the whole local/ dir captures every suite in one shot for both single-suite and
# Combined hosts. Wipe $ResultsDir first so the host mirrors the device — otherwise a
# previously-failing test that now passes (no fresh image written) would leave its stale
# failure PNG behind and mislead CompareGold.
Write-Host "Pulling results -> $ResultsDir (cleared first)"
if (Test-Path $ResultsDir) { Remove-Item -Recurse -Force (Join-Path $ResultsDir '*') }
else { New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null }
try { Copy-FromApp 'files/tests/local' $ResultsDir }
catch { Write-Warning "Pulling the results failed: $_" }

# The device's cache holds the pushed one, so pulling it over the host copy adds what this run compiled.
# The cache only saves time, so a failed pull doesn't fail the run.
if ($CacheDir) {
    Write-Host "Pulling effect cache files/cache -> $CacheDir"
    New-Item -ItemType Directory -Force -Path $CacheDir | Out-Null
    try { Copy-FromApp 'files/cache' $CacheDir }
    catch { Write-Warning "Pulling the effect cache failed, so the next run compiles this run's new effects again: $_" }
}

# Native crashes: the crash log buffer has the abort message and the crashing thread's backtrace;
# tombstones have every thread's backtrace. Both ship with the results.
$crashLog = (Invoke-Adb logcat -b crash -d -v threadtime 2>$null) -join "`n"
if ($crashLog.Trim()) {
    Set-Content -Path (Join-Path $ResultsDir "$Package.crash.logcat.txt") -Value $crashLog
    Write-Host "Native crash log saved:"
    $crashLog -split "`n" | Where-Object { $_ -match 'Fatal signal|Abort message' } | ForEach-Object { Write-Host "  $_" }
}
if ($canReadTombstones) {
    $tombstones = (Invoke-Adb shell "ls /data/tombstones" 2>$null) -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^tombstone_\d+$' }
    if ($tombstones) {
        $tombstoneDir = Join-Path $ResultsDir "tombstones"
        New-Item -ItemType Directory -Force -Path $tombstoneDir | Out-Null
        foreach ($t in $tombstones) { Invoke-Adb pull "/data/tombstones/$t" (Join-Path $tombstoneDir "$t.txt") 2>$null | Out-Null }
        Write-Host "Pulled $(@($tombstones).Count) tombstone(s) -> $tombstoneDir"
    }
}

# 9. Parse TRX for pass/fail. The app kills its own process, so its exit code doesn't reach this
# script: the run counts as complete only when the runner wrote run-end.txt after its last suite.
$incomplete = if ($timedOut) { "it timed out after ${TimeoutSeconds}s" }
              elseif (-not (Test-Path (Join-Path $ResultsDir 'run-end.txt'))) { "the app exited before run-end.txt was written (crash?)" }
$trxFiles = Get-ChildItem -Path $ResultsDir -Recurse -Filter "*.trx" -ErrorAction SilentlyContinue
if (-not $trxFiles) {
    Write-Warning "No TRX files in $ResultsDir -- tests may not have run$(if ($incomplete) { ": $incomplete" })."
    exit 2
}

$totalFailed = 0
foreach ($trx in $trxFiles) {
    [xml]$doc = Get-Content $trx.FullName
    $counters = $doc.TestRun.ResultSummary.Counters
    function Get-CounterInt($node, $name) {
        $v = $node.GetAttribute($name); if ($v) { return [int]$v } else { return 0 }
    }
    $failed = Get-CounterInt $counters 'failed'
    $total  = Get-CounterInt $counters 'total'
    $passed = Get-CounterInt $counters 'passed'
    Write-Host "$($trx.Name): total=$total passed=$passed failed=$failed"
    $totalFailed += $failed
}

if ($totalFailed -gt 0) {
    Write-Host "FAILED: $totalFailed test(s)." -ForegroundColor Red
}
if ($incomplete) {
    Write-Host "FAILED: the test run didn't finish, $incomplete. The TRX files cover only the suites that ran." -ForegroundColor Red
}
if ($totalFailed -gt 0) { exit 1 }
if ($incomplete) { exit 3 }

Write-Host "OK" -ForegroundColor Green
exit 0

} finally {
    # Stop the background `adb logcat` Start-Process children. These are parented to the
    # adb server (not pwsh), so without an explicit stop they survive script termination
    # and keep the action's process group alive past the SIGTERM grace window.
    if ($logcatProc -and -not $logcatProc.HasExited) {
        Stop-Process -Id $logcatProc.Id -Force -ErrorAction SilentlyContinue
    }
    if ($liveLogcatProc -and -not $liveLogcatProc.HasExited) {
        Stop-Process -Id $liveLogcatProc.Id -Force -ErrorAction SilentlyContinue
    }
    # Now that the pre-pull wipe is past, move the logcat into ResultsDir so it ships with
    # the test artifact rather than orphaned alongside it. (It had to live outside ResultsDir
    # during the run — see step 6's comment — otherwise the wipe would unlink the file out
    # from under the still-writing adb-logcat child.) A run that fails before the pull has no ResultsDir yet.
    if ($logcatPath -and (Test-Path $logcatPath)) {
        try {
            New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null
            Move-Item -Force $logcatPath (Join-Path $ResultsDir (Split-Path -Leaf $logcatPath))
        } catch { }
    }
    # On a normal run the on-device runner has already called Environment.Exit; force-stop
    # is idempotent there and stops the APK on cancellation paths (Ctrl-C / workflow cancel).
    try { Invoke-Adb shell am force-stop $Package 2>$null | Out-Null } catch { }
    if ($startedEmulator -and -not $KeepEmulator) {
        Write-Host "Killing emulator we started..."
        try { Invoke-Adb emu kill 2>$null | Out-Null } catch { }
    }
}
