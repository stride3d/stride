# Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
# Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

# A check of a launcher setup: the older setup per-user, the newer one over it, a start from the Start menu, then a quiet
# uninstall while the launcher runs. Put the two setups in the work folder first:
#   launcher\old\StrideSetup-win-x64.msi, for example from the GitHub release launcher-setup/<version>
#   launcher\new\StrideSetup-win-x64.msi, built with PackageInstaller (see docs/launcher/packaging.md#testing-the-setup)
# Start the sandbox with -Fresh -NoSystemDotnet. The start installs the tool from nuget.org, with the sandbox's .NET.
. C:\sbx\tools\Launcher.ps1
$PerUser = 'ALLUSERS=2 MSIINSTALLPERUSER=1 /qn'

Invoke-Msi old "$Sbx\launcher\old\StrideSetup-win-x64.msi" $PerUser
Get-LauncherState 'after the older setup'
Invoke-Msi new "$Sbx\launcher\new\StrideSetup-win-x64.msi" $PerUser
Get-LauncherState 'after the upgrade'

Set-NuGetSources
$shortcut = Get-LauncherShortcut
"$(Stamp) start $shortcut"
Start-Process $shortcut
Wait-Launcher { Test-LauncherWindow } 600 'start'
Start-Sleep 5
Shot 'launcher-started'
Get-LauncherState 'after the start'
Copy-LauncherLogs 'start'

# The uninstall action of the setup runs without the job's PATH: it finds .NET where an installed one is
if (-not (Test-Path "$env:ProgramFiles\dotnet\dotnet.exe")) { cmd /c mklink /J "$env:ProgramFiles\dotnet" $Sandbox.dotnetRoot | Out-Null }
Invoke-Msi uninstall (Get-LauncherProductCode) '/qn'
Start-Sleep 5
Get-LauncherState 'after the quiet uninstall'
