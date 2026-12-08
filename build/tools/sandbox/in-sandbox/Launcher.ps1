# Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
# Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

# Helpers for the jobs that test the launcher: its setup (StrideSetup-<rid>.msi), its bootstrapper and the .NET tool. A job
# loads them after the helpers of GameStudio.ps1 with: . C:\sbx\tools\Launcher.ps1
# See README.md and docs/launcher/packaging.md#testing-the-setup.

$LauncherUpgradeCode = '{B48CDC88-F979-46BC-B73C-E65080AE8F3A}'
$LauncherTools = "$env:USERPROFILE\.dotnet\tools"
$LauncherLogs = "$env:LOCALAPPDATA\Stride\logs"

Add-Type @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices; using System.Text;
public static class LauncherWindows {
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    public static int ProcessId(long h) { uint pid; GetWindowThreadProcessId(new IntPtr(h), out pid); return (int)pid; }
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    // The visible console windows, of conhost or Windows Terminal
    public static List<string> Consoles() {
        var r = new List<string>();
        EnumWindows((h, l) => {
            if (IsWindowVisible(h)) {
                var c = new StringBuilder(256); GetClassName(h, c, 256);
                if (c.ToString() == "ConsoleWindowClass" || c.ToString() == "CASCADIA_HOSTING_WINDOW_CLASS") {
                    var t = new StringBuilder(512); GetWindowText(h, t, 512); r.Add("0x" + h.ToInt64().ToString("x") + " '" + t + "'");
                }
            }
            return true;
        }, IntPtr.Zero);
        return r;
    }
}
'@

# uia.exe needs .NET: once Hide-Dotnet has run, it gets it for its own calls only
function Invoke-SandboxUia {
    $env:DOTNET_ROOT = $Sandbox.dotnetRoot
    try { & "$Sbx\tools\uia.exe" @args } finally { Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue }
}

# Makes the job a user's machine: no .NET on PATH, no DOTNET_ROOT, the default package folder. What the job starts next (a
# setup, the launcher) finds only the .NET that it installs. Start the sandbox with -NoSystemDotnet, else .NET is in Program
# Files too.
function Hide-Dotnet {
    $env:PATH = (($env:PATH -split ';') | Where-Object { $_ -and -not (Test-Path (Join-Path $_ 'dotnet.exe')) }) -join ';'
    Remove-Item Env:DOTNET_ROOT, Env:NUGET_PACKAGES -ErrorAction SilentlyContinue
    $script:Uia = 'Invoke-SandboxUia'
    "$(Stamp) .NET hidden; dotnet on PATH: '$((Get-Command dotnet -ErrorAction SilentlyContinue).Source)'"
}

# The NuGet sources of the user, as the launcher reads them: the -Feeds folders, then nuget.org.
function Set-NuGetSources([string[]]$Feeds = @()) {
    $sources = @($Feeds | ForEach-Object { "<add key=`"feed$([array]::IndexOf($Feeds, $_))`" value=`"$_`" />" }) + '<add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />'
    New-Item -ItemType Directory -Force "$env:APPDATA\NuGet" | Out-Null
    Set-Content "$env:APPDATA\NuGet\NuGet.Config" "<?xml version=`"1.0`" encoding=`"utf-8`"?><configuration><packageSources><clear />$($sources -join '')</packageSources></configuration>"
}

# Runs msiexec on an .msi (install) or a {ProductCode} (uninstall) and waits. Prints the exit code and the lines of its
# verbose log (logs\<Name>.msi.log) that tell the upgrade, the install context and the errors.
function Invoke-Msi([string]$Name, [string]$Package, [string]$Arguments = '/qn') {
    $log = "$Sbx\logs\$Name.msi.log"
    Remove-Item $log -ErrorAction SilentlyContinue
    $verb = if ($Package -like '{*') { '/x' } else { '/i' }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process msiexec.exe "$verb `"$Package`" $Arguments /l*v `"$log`"" -Wait -PassThru
    "$(Stamp) msiexec $Name : exit $($p.ExitCode) after $([int]$watch.Elapsed.TotalSeconds) s"
    Get-Content $log -ErrorAction SilentlyContinue |
        Select-String 'STRIDE_KEEP_PER_MACHINE|FindRelatedProducts: Found|Property\(S\): (ALLUSERS|OLDPRODUCTS|APPDIR)|Action start .*RemoveExistingProducts|Error \d{4}|Return value 3|-- (Installation|Removal)|Windows Installer (installed|removed|reconfigured)' |
        Select-Object -First 40 | ForEach-Object { "    | $($_.Line.Trim())" }
}

# The ProductCode of the installed setup, or $null.
function Get-LauncherProductCode { @((New-Object -ComObject WindowsInstaller.Installer).RelatedProducts($LauncherUpgradeCode)) | Select-Object -First 1 }

# Prints what a setup changes: the Apps entries, the installed MSI products, the Software\Stride keys, the files of the
# install folders, the shortcuts and taskbar pins, the tool and the running launchers.
function Get-LauncherState([string]$Label = '') {
    "--- $(Stamp) launcher state $Label"
    foreach ($root in 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall') {
        Get-ChildItem $root -ErrorAction SilentlyContinue | Get-ItemProperty | Where-Object { $_.DisplayName -like 'Stride*' } |
            ForEach-Object { "  Apps $($root.Substring(0, 4))$(if ($root -match 'WOW6432') { '-32' }) [$($_.PSChildName)] '$($_.DisplayName)' $($_.DisplayVersion) SystemComponent=$($_.SystemComponent)" }
    }
    $installer = New-Object -ComObject WindowsInstaller.Installer
    foreach ($code in @($installer.RelatedProducts($LauncherUpgradeCode))) {
        "  MSI $code $($installer.ProductInfo($code, 'VersionString')) $(if ($installer.ProductInfo($code, 'AssignmentType') -eq '1') { 'per-machine' } else { 'per-user' })"
    }
    foreach ($key in 'HKCU:\Software\Stride', 'HKLM:\Software\Stride', 'HKLM:\Software\WOW6432Node\Stride') {
        if (Test-Path $key) { "  Key $key Path='$((Get-ItemProperty $key -ErrorAction SilentlyContinue).Path)'" }
    }
    foreach ($folder in "$env:LOCALAPPDATA\Programs\Stride", "$env:ProgramFiles\Stride", "${env:ProgramFiles(x86)}\Stride") {
        Get-ChildItem $folder -File -ErrorAction SilentlyContinue | ForEach-Object { "  File $($_.FullName) $($_.VersionInfo.FileVersion)" }
    }
    $shell = New-Object -ComObject WScript.Shell
    $taskbar = "$env:APPDATA\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"
    foreach ($folder in [Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('CommonPrograms'), [Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('CommonDesktopDirectory'), $taskbar) {
        Get-ChildItem $folder -Filter *.lnk -Recurse -Depth 1 -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match 'Stride' } |
            ForEach-Object { $target = $shell.CreateShortcut($_.FullName).TargetPath; "  Shortcut $($_.FullName) -> $target$(if (-not (Test-Path $target)) { ' (MISSING)' })" }
    }
    $versions = Get-ChildItem "$LauncherTools\.store\stride.launcher" -Directory -ErrorAction SilentlyContinue
    "  Tool $(if ($versions) { $versions.Name -join ', ' } else { 'not installed' })"
    foreach ($p in Get-Process Stride.Launcher -ErrorAction SilentlyContinue) { "  Running $($p.Id) $($p.Path) $((Get-Item $p.Path -ErrorAction SilentlyContinue).VersionInfo.ProductVersion)" }
}

# The Start menu shortcut of the launcher, as a user starts it.
function Get-LauncherShortcut {
    Get-ChildItem ([Environment]::GetFolderPath('Programs')), ([Environment]::GetFolderPath('CommonPrograms')) -Filter *.lnk -Recurse -Depth 1 -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match 'Stride' } | Select-Object -First 1 -ExpandProperty FullName
}

# True when the main window of the tool -Version (a part of its path, such as 7.0.2) is open.
function Test-LauncherWindow([string]$Version = '') {
    @(Get-Process Stride.Launcher -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 -and $_.Path -like "$LauncherTools\*" -and $_.Path -like "*$Version*" }).Count -gt 0
}

# The boxes of the launcher and the bootstrapper (all their windows but the main window of the tool), with their texts.
function Get-LauncherBoxes {
    foreach ($line in & $Uia windows | Where-Object { $_ -match ' Stride\.Launcher |Privacy Policy' }) {
        $hwnd = Get-Hwnd $line
        # Read now, as the window is visible: a main window that has just opened isn't the MainWindowHandle of an older read
        $process = Get-Process -Id ([LauncherWindows]::ProcessId([Convert]::ToInt64($hwnd.Substring(7), 16))) -ErrorAction SilentlyContinue
        if ($process -and $process.Path -like "$LauncherTools\*" -and ('hwnd:0x{0:x}' -f $process.MainWindowHandle.ToInt64()) -eq $hwnd) { continue }
        [pscustomobject]@{ Hwnd = $hwnd; Line = $line; Texts = (@(& $Uia text $hwnd '*' Text 2>$null | Where-Object { $_ }) -join ' / ') }
    }
}

# Waits until -Until is true, and answers as a user does: agrees to the privacy policy, Yes to a question, OK to a message
# such as the "closes now" of an update. Stops at a failure box (it has a Repair button). Prints each new launcher, msiexec
# and dotnet process, each new box with its texts (and a picture of it, shots\<Name>-box-<s>.png), and each console window
# that opens: the launcher must never show one.
function Wait-Launcher([scriptblock]$Until, [int]$TimeoutSec = 600, [string]$Name = 'launcher') {
    $baseline = [LauncherWindows]::Consoles()
    $seen = @{}
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt $TimeoutSec) {
        $t = [int]$watch.Elapsed.TotalSeconds
        foreach ($c in [LauncherWindows]::Consoles()) { if ($baseline -notcontains $c -and -not $seen[$c]) { $seen[$c] = 1; "  [$t s] CONSOLE $c" } }
        foreach ($p in Get-Process Stride.Launcher, msiexec, dotnet -ErrorAction SilentlyContinue) {
            $key = "$($p.Name) $($p.Id)"
            if (-not $seen[$key] -and $p.Path) { $seen[$key] = 1; "  [$t s] $key $($p.Path) $((Get-Item $p.Path -ErrorAction SilentlyContinue).VersionInfo.ProductVersion)" }
        }
        foreach ($box in Get-LauncherBoxes) {
            $key = "$($box.Hwnd) $($box.Texts)"
            if ($seen[$key]) { continue }
            $seen[$key] = 1
            "  [$t s] BOX $($box.Line)"
            "    texts: $($box.Texts)"
            Shot "$Name-box-$t" | Out-Null
            if ($box.Line -match 'Privacy Policy') {
                & $Uia invoke $box.Hwnd 'I agree' CheckBox | Out-Null
                Start-Sleep 1
                & $Uia invoke $box.Hwnd 'I Accept' Button | Out-Null
                '    -> agreed to the privacy policy'
            } elseif ((& $Uia find $box.Hwnd '=Repair' Button 2>$null) -match 'Repair') {
                throw "failure box: $($box.Texts)"
            } elseif ((& $Uia find $box.Hwnd '=Yes' Button 2>$null) -match 'Yes') {
                Start-Sleep 2; & $Uia invoke $box.Hwnd '=Yes' Button | Out-Null; '    -> Yes'
            } elseif ((& $Uia find $box.Hwnd '=OK' Button 2>$null) -match 'OK') {
                Start-Sleep 2; & $Uia invoke $box.Hwnd '=OK' Button | Out-Null; '    -> OK'
            }
        }
        if (& $Until) { return "$(Stamp) $Name done after $([int]$watch.Elapsed.TotalSeconds) s" }
        Start-Sleep -Milliseconds 500
    }
    Shot "$Name-timeout" | Out-Null
    throw "$Name not done after $TimeoutSec s"
}

# Closes the launcher as a user does, then ends what is left after 5 s.
function Stop-Launcher {
    Get-Process Stride.Launcher -ErrorAction SilentlyContinue | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    Start-Sleep 5
    Get-Process Stride.Launcher -ErrorAction SilentlyContinue | Stop-Process -Force
}

# Copies the logs of the bootstrapper and the launcher to logs\<Name>-<file>, and prints their last lines.
function Copy-LauncherLogs([string]$Name, [int]$Lines = 15) {
    foreach ($file in Get-ChildItem $LauncherLogs -Filter *.log -ErrorAction SilentlyContinue) {
        "--- $($file.Name), last $Lines lines"
        Get-Content $file.FullName -Tail $Lines | ForEach-Object { "    | $_" }
        Copy-Item $file.FullName "$Sbx\logs\$Name-$($file.Name)" -Force
    }
}
