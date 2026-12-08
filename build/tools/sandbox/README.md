# Game Studio in Windows Sandbox

This kit runs Game Studio in [Windows Sandbox](https://learn.microsoft.com/windows/security/application-security/application-isolation/windows-sandbox/), a clean Windows that is thrown away after use. You (or your coding agent) start Game Studio there, click and type in it, take pictures, read its log, and run the game. Use it to check an editor change on a machine without your settings, caches or installs. It also tests the launcher and its setup (see [Launcher jobs](#launcher-jobs)).

It is a tool for interactive checks, run by hand. The editor tests that compare fixed screenshots are in [tests/editor](../../../tests/editor) and run on CI.

## Requirements

- Windows 11 Pro, Enterprise or Education, version 24H2 or later (Windows Sandbox is not on Home; the `wsb` command came with 24H2).
- Windows Sandbox turned on. As administrator, then restart:
  ```powershell
  Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM
  ```
- The .NET SDK of [global.json](../../../global.json). The sandbox uses the host's `dotnet`.
- The Visual C++ runtime on the host, which `start` copies into the sandbox. Without it, the sandbox installs it, which takes 4 more minutes.
- For a Debug build of a game: the D3D debug layers on the host (Settings > System > Optional features > Graphics Tools). Without them, the game fails with `0x887A002D`.

## Commands

All commands are verbs of [sandbox.ps1](sandbox.ps1), run from Windows PowerShell or `pwsh` on the host.

```powershell
# 1. Build Game Studio and the game templates of this checkout (Debug)
dotnet build sources\editor\Stride.GameStudio\Stride.GameStudio.csproj -c Debug
dotnet build sources\templates\Stride.Templates.Games\Stride.Templates.Games.csproj -c Debug

# 2. Start a sandbox and set it up (about 30 seconds; a few when it is already running)
.\build\tools\sandbox\sandbox.ps1 start

# 3. Run jobs: PowerShell scripts that run inside the sandbox, with the helpers of in-sandbox\GameStudio.ps1 loaded
.\build\tools\sandbox\sandbox.ps1 run -File build\tools\sandbox\examples\open-change-save-run.ps1 -TimeoutSec 1800
.\build\tools\sandbox\sandbox.ps1 run -Script 'Shot now; Get-GsWindows'

# 4. Look at the pictures (in <work folder>\shots); crop one to read a detail
.\build\tools\sandbox\sandbox.ps1 shot -Name now
.\build\tools\sandbox\sandbox.ps1 crop -Name now -Rect 0,0,800,600

# 5. Stop: the sandbox and all it changed inside are gone; the work folder stays
.\build\tools\sandbox\sandbox.ps1 stop
```

To check a released Game Studio instead, start with its version. It is restored inside the sandbox from nuget.org, or first from a folder of packages with `-Feed`:

```powershell
.\build\tools\sandbox\sandbox.ps1 start -GameStudioVersion 4.4.2
```

Options of `start`: `-Configuration Release`, `-NoGpu` (WARP instead of the host's GPU), `-MemoryGB` (16 by default, decimals such as 8.5 work, 12 is enough for Game Studio; `start` refuses when the host has less memory available, as the sandbox exits or freezes when the host runs out), `-NoHostCache` (released Game Studio: restore everything from nuget.org), `-NoSystemDotnet` (the host's .NET at `C:\sbx-dotnet`, found only by the jobs, through `PATH` and `DOTNET_ROOT`: to test an installer on a Windows without .NET; a job clears both before it starts the program under test), `-ShowWindow` (the sandbox window on your desktop), `-Fresh` (a new sandbox), `-WaitMinutes N` (wait for a sandbox in use).

## The work folder

Each checkout has a work folder, `%LOCALAPPDATA%\Stride\Sandbox\<checkout folder name>` (or `-WorkDir`). It is `C:\sbx` inside the sandbox, and it stays when the sandbox stops:

| Folder | What it holds |
|---|---|
| `jobs\` | Each job, its output (`.log`) and exit code (`.done`) |
| `shots\` | Pictures |
| `logs\` | Logs that jobs copy there |
| `projects\` | Games made or copied by jobs. Game Studio edits them here. |
| `nuget-packages\` | What the sandbox restored, so a new sandbox restores faster |
| `tools\` | `uia.exe`, `fchook.dll`, `GameStudio.ps1`, `Launcher.ps1` |

The repo is mapped read-only at its own path, and so is your NuGet packages folder, where the repo's builds find their packages. A `NuGet.Config` in the parent folder of the repo names that folder as a fallback package folder, so that Game Studio finds the packages of the repo's DLLs there; the games of `projects\` don't see it. Game Studio and the asset compiler write next to their exe (`local`, `roaming`, `cache`): `start` puts writable folders of the work folder there.

## One sandbox at a time

Windows Sandbox runs one sandbox at a time. `start` takes a lock (`%LOCALAPPDATA%\Stride\Sandbox\lock.json`) for an owner: the CodeAlta session (`CODEALTA_SESSION_ID`), `-Owner`, or else your Windows user.

- The lock stays until `stop`. An agent that stops to ask you something keeps its sandbox as it is.
- `start` by the owner reuses its running sandbox. Another owner's `start` fails and says who holds it; `-WaitMinutes` waits instead.
- `status` shows the owner, the work folder, and how long it has been idle.
- A lock whose sandbox is gone (host restart or sleep) is free: the next `start` takes it. The work folder is on the host, so projects, jobs and pictures are still there; only what was installed inside is lost.
- `stop -Force` stops the sandbox of another owner and releases its lock, for example when the session that held it was deleted.

## Writing jobs

A job is a PowerShell script that runs in the desktop session of the sandbox. [in-sandbox/GameStudio.ps1](in-sandbox/GameStudio.ps1) gives it:

| Helper | What it does |
|---|---|
| `New-Game <name>` | Makes a game in `C:\sbx\projects\<name>` from the game templates of the Game Studio under test; returns its solution |
| `Start-Gs <solution> [-FirstChanceLog]` | Starts Game Studio. `-FirstChanceLog` logs every first-chance exception to `logs\fchook-<pid>.log`: the exceptions Game Studio catches and never logs |
| `Wait-Session <title> [-AllowErrors]` | Waits for the session to open, answers the Upgrade question, fails at any other dialog or a crash. A session that opens with errors fails with them; with `-AllowErrors`, it closes the "Operation failed." window and returns them. A session that fails to open always fails with its errors |
| `Save-Session <title> [<folder>]` | Presses Ctrl+S and waits for the end of the save: the `*` of unsaved changes leaves the title and the "Saving session" window is gone. A Game Studio without that `*` (4.4) has saved when an asset file under `<folder>` is written. Fails when the save fails |
| `Clear-Dialogs <title>` | Answers the dialogs that came up: "reload the assemblies" gets Don't reload, others OK |
| `Shot <name>` | Picture of the screen: `shots\<name>.png` |
| `Copy-EditorLog <title> <name>` | The Editor tab of the Output panel to `logs\<name>.txt` |
| `Run-Game <exe> <name>` | Runs a game, takes two pictures, prints its output, and closes it |
| `Wait-Until { condition } <seconds> <what>` | Polls until true, fails after the timeout |
| `Get-CrashReport` | The exception of the newest crash report |
| `Test-Crash`, `Get-GsWindows`, `Get-Dialogs` | State of Game Studio |

`$Uia` is the UI driver ([uia.cs](uia.cs)): run `& $Uia` for its commands. It finds windows by a part of their title and elements by a part of their name or automation id, with an optional control type:

```powershell
& $Uia tree 'MyGame.slnx' 3                         # what the window holds
& $Uia invoke 'MyGame.slnx' 'Directional light' TreeItem
& $Uia key ctrl+s
& $Uia drag 2166 545 2166 420 ctrl                  # screen pixels, Ctrl held
```

[examples/open-change-save-run.ps1](examples/open-change-save-run.ps1) is a whole check: it makes a game, changes the color of its light in Game Studio, saves, builds and runs the game.

### Launcher jobs

A job that tests the launcher, its setup or its bootstrapper loads [in-sandbox/Launcher.ps1](in-sandbox/Launcher.ps1) with `. C:\sbx\tools\Launcher.ps1`. Start the sandbox with `-Fresh -NoSystemDotnet`, as on a Windows without .NET; `-MemoryGB 4` is enough. What to test is in [docs/launcher/packaging.md](../../../docs/launcher/packaging.md#testing-the-setup).

| Helper | What it does |
|---|---|
| `Invoke-Msi <name> <msi or {ProductCode}> [<arguments>]` | Installs or uninstalls with `msiexec` and waits. Prints the exit code and the lines of its log (`logs\<name>.msi.log`) about the upgrade, the install context and the errors |
| `Get-LauncherState [<label>]` | Prints the Apps entries, the MSI products, the `Software\Stride` keys, the installed files, the shortcuts and taskbar pins, the tool and the running launchers |
| `Get-LauncherShortcut`, `Get-LauncherProductCode` | The Start menu shortcut; the ProductCode of the installed setup |
| `Set-NuGetSources [<folders>]` | The user's NuGet sources, which the launcher reads: the folders, then nuget.org |
| `Hide-Dotnet` | Takes .NET off the job's `PATH` and `DOTNET_ROOT`, so that what the job starts next finds only the .NET it installs. `$Uia` still works |
| `Wait-Launcher { condition } <seconds> <name>` | Waits for the condition, and answers as a user does: agrees to the privacy policy, Yes to a question, OK to a message. Fails at a box with Repair. Prints each new process, box and console window (the launcher must never show one) |
| `Test-LauncherWindow [<version>]` | True when the main window of the tool is open |
| `Stop-Launcher`, `Copy-LauncherLogs <name>` | Closes the launcher; copies the logs of the bootstrapper and the launcher to `logs\` |

[examples/launcher-upgrade.ps1](examples/launcher-upgrade.ps1) installs an older setup, upgrades it, starts the launcher from the Start menu, and uninstalls it quietly while it runs.

## Things that bite

- Build Game Studio on the host after every change to the repo, before you start it in the sandbox. When it starts, Game Studio builds the template package of the repo and what it references; that build must find everything up to date, since the repo is read-only in the sandbox.
- The first session of a sandbox takes a few minutes to open: the editor compiles its shaders.
- A session that opens with errors (a failed NuGet restore, a missing asset) keeps the "Opening session" window open, with "Operation failed." and its log, until Close is clicked. The project is open behind it.
- In Windows PowerShell, `$ErrorActionPreference = 'Stop'` turns each line a program writes to stderr into an error. Check `$LASTEXITCODE` instead.
- Some controls are not in the UI Automation tree, such as the hex box of the color editor. Click them inside the rectangle of their row, which `uia find` gives (see the example).
- Entity rows of the scene tree are `EntityViewModel` DataItems without names: `invoke` them by index, in the order of the tree.
- Files written from the host into the work folder raise no file-change event in the sandbox: Game Studio doesn't see them. Change project files from a job.
- `uia text` reads the Editor tab of the Output panel; the Build and Project tabs read back empty, so take a picture. Invoking a tab of that panel keeps the focus there until Game Studio restarts: read it last.
- Asset rows are selected with `invoke` on a ListItem named `{<type>ViewModel: <url>}` (`uia tree` lists them); clicks don't select them. Save with `Save-Session` while an asset is selected: a job that goes on before the save is over (or kills Game Studio) loses the change.
- A save or an undo that touches a `.cs` file brings a reload question up to 20 seconds later, and it blocks the next step without an error: `Clear-Dialogs` before each step, and check that the step did what you expected.
- `ctrl+shift+d` (the debug window) does nothing while the scene view has the focus. Close that window before a save: while it is open, a save never finishes.
- Thumbnails come within about a minute. When all of them stay placeholders, the thumbnail generator failed: that is a real bug.
- A game left running locks its files for the next build: `Run-Game` always closes it.
- Only Direct3D 11 was tried in the sandbox.
- With `-NoSystemDotnet`, only the jobs find .NET. A program that Windows Installer starts, such as a custom action of a setup, doesn't get the job's `PATH`. To give it .NET where an installed one would be, run `cmd /c mklink /J "$env:ProgramFiles\dotnet" C:\sbx-dotnet` in the job.
- winget doesn't work in the sandbox, and `Repair-WinGetPackageManager` stops at the GitHub API limit (60 requests an hour without a token). On the host, download the files of the latest winget release into the work folder with `gh release download -R microsoft/winget-cli -p '*.msixbundle' -p 'DesktopAppInstaller_Dependencies.zip'`, and unzip the dependencies. In the job, install them with `Add-AppxPackage -Path <msixbundle> -DependencyPath (Get-ChildItem <dependencies>\x64\*.appx).FullName`. Then remove the `msstore` source, which fails there (`winget source remove msstore`), and pass `--source winget` to each command.
