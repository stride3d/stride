# Launcher Self-Update

The launcher looks for a newer version of itself at each start, before the user can act: `MainViewModel.FetchOnlineData` calls [SelfUpdater.cs](../../sources/launcher/Stride.Launcher/Services/SelfUpdater.cs). How it updates depends on what runs:

- **The .NET tool** (7.x, `ToolMode.Current` is set): `dotnet tool update` runs in a script once the launcher has exited. See [The tool](#the-tool).
- **A launcher that is not a tool:** the 6.x launchers installed by the old setups, and a build that a developer runs from `bin`. It swaps its own files. See [6.x launchers: file swap](#6x-launchers-file-swap).

Both read the same [update rules](#update-rules) and the same [pre-release setting](#pre-releases).

## Version probe

`SelfUpdater.Version` is read once from the assembly's `AssemblyInformationalVersionAttribute`. The package id is taken from `AssemblyProductAttribute.Product`.

`SelfUpdater.FindUpdatesAsync` returns the packages newer than the current version from the user's NuGet sources, less the pre-releases that `SelfUpdater.IsUpdateCandidate` drops (see [Pre-releases](#pre-releases)).

## Update rules

Each package carries its rules in an `update:` line of its description:

```
update: [checkpoint] [reinstall-below=<version>] [setup=<url>] [requires-dotnet=<major>]
```

- **`checkpoint`**: every older launcher updates to this package before any newer one. The [migration package](#the-migration-to-the-tool) has it.
- **`reinstall-below`**: launchers below this version can't reach this package by swapping their files, so they install its setup. The tool packages have it.
- **`setup`**: the setup that a launcher below `reinstall-below` installs. It must be an `.exe`: launchers save the download as `StrideSetup-<guid>.exe` and start it.
- **`requires-dotnet`**: the lowest .NET SDK major that installs this package, 10 when absent (`UpdateLine.MinimumSdkMajor`). Add it to the tool's description in [Stride.Launcher.csproj](../../sources/launcher/Stride.Launcher/Stride.Launcher.csproj) in the release that drops a TFM: `dotnet tool update` keeps the old version when the SDK is older than every TFM of the package, without a word.

`SelfUpdater.ChooseUpdate` takes the first candidate with `checkpoint`, otherwise the newest one. Only the rules of that package count. Unknown words are skipped, so that a later launcher can add rules without breaking the older ones.

[Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets) fills the line of the migration package. The tool packages have `update: reinstall-below=7.0.0` and no `setup=`. A 6.x launcher sees them among its candidates, since they have the same id, but it can't swap its files for a tool: it must reinstall, has no setup to run, and so stays as it is. The migration package, a checkpoint below them, takes it to the tool instead.

## Pre-releases

A launcher pre-release (`7.1.0-beta1`) is built with a version suffix (see [packaging.md](packaging.md#versions)). Only launchers whose user opted in update to it: the launcher settings (the gear in the title bar) have a "Receive launcher pre-releases" check box (`LauncherSettings.IncludePrereleaseUpdates`). The setting applies from the next start; checking right away could run alongside the update check of startup. Turning it off doesn't downgrade: the launcher stays on its pre-release until a newer release comes out.

A pre-release launcher, e.g. installed with `dotnet tool install --version 7.1.0-beta1`, always takes the newer pre-releases of its own version, then its release: `7.1.0-beta1` gets `7.1.0-beta2` and `7.1.0`, but `7.2.0-beta1` only with the setting on. Once on the release, only the setting decides.

Launchers before 6.0.1 have no such filter: see [Launchers before 6.0.1](#launchers-before-601).

NuGet compares `beta10` before `beta2` (text), so the pre-release number stays from 1 to 9.

## The tool

[ToolUpdater.cs](../../sources/launcher/Stride.Launcher/Services/ToolUpdater.cs) runs at each start of the tool. Its steps go to `launcher.log`, in the logs folder of `StrideFolders.Data` (`%LocalAppData%\stride\logs`, `~/.local/share/stride/logs` or `~/Library/Application Support/stride/logs`).

```mermaid
flowchart TD
    Start["ToolUpdater.RunAsync"]
    Result{"The update of the<br/>previous run failed?"}
    Report["Say so, keep its version<br/>(FailedUpdate)"]
    Choose{"SelfUpdater.ChooseUpdate:<br/>a newer version?"}
    Offer{"FailedUpdate.Offer"}
    Ask["Try again, or Not now<br/>for 7 days"]
    Sdk{"The SDK of its<br/>requires-dotnet is there?"}
    InstallSdk["Windows: offer to install it<br/>elsewhere: say where to get it"]
    Box["Say that the launcher closes"]
    Script["ToolUpdateScript.StartAsync,<br/>Environment.Exit(0)"]
    Entries["Windows: BootstrapperSetup.RunAsync<br/>Linux, macOS: DesktopEntry.Register"]

    Start --> Result
    Result -- "yes" --> Report
    Result -- "no" --> Choose
    Choose -- "no" --> Entries
    Choose -- "yes" --> Offer
    Offer -- "Mandatory" --> Sdk
    Offer -- "Ask" --> Ask
    Ask -- "Try again" --> Sdk
    Ask -- "Not now" --> Entries
    Offer -- "PutOff" --> Entries
    Sdk -- "yes" --> Box --> Script
    Sdk -- "no" --> InstallSdk
```

1. **The previous update.** `ToolUpdateScript.ConsumeResult` reads the result that the update script wrote, and deletes it. After a failure, the launcher says so, with the path of `update.log`, and doesn't try again in this run: the script would start it again, and it would try again in a loop. The version that failed is kept in `update/failed` (`FailedUpdate`).
2. **The choice.** The same `FindUpdatesAsync` and `ChooseUpdate` as the 6.x launchers. A tool never reinstalls: every tool version is at least the `reinstall-below` of every tool package.
3. **A version that failed on this machine before.** `FailedUpdate.Offer` asks whether to try again or to put it off for 7 days, since some machines fail at each attempt. A newer version is offered as any update.
4. **The SDK.** `dotnet tool update` needs the SDK of the package's `requires-dotnet`. On Windows the launcher offers to install it (Microsoft's installer, machine-wide). Elsewhere it shows where to download it. Without it, the launcher stays on its version.
5. **The restart.** A box says that the launcher closes for the update: the update runs without a window, and without a word it would look like a crash. Then the launcher starts the update script and exits.

With no update to run, the launcher brings what the system shows up to date. On Windows that is the bootstrapper's setup that the tool carries (`BootstrapperSetup`, see [packaging.md](packaging.md#setup)). On Linux and macOS it is the menu entry (`DesktopEntry`, see [cross-platform.md](cross-platform.md#menu-entries)). A failure there only goes to the log: the next start does it again.

### The update script

The files of the tool can't change while it runs: on Windows `dotnet tool update` fails with "Access to the path is denied" and keeps the old version. [ToolUpdateScript.cs](../../sources/launcher/Stride.Launcher/Services/ToolUpdateScript.cs) writes a script into the `update` folder of `StrideFolders.Data`, which runs after the launcher has exited:

| OS | Script | Started as |
|---|---|---|
| Windows | `update.cmd` | `cmd.exe /d /c`, without a console window |
| Linux | `update.sh` | `nohup /bin/sh`, detached from the launcher |
| macOS | `update.sh` | the executable of a helper bundle, `Stride Launcher Update.app`, started with `open -n -g`: launchd ends what an application started once it exits, a detached process too |

The script:

1. Writes `started`. The launcher exits only once that file is there (up to 20 seconds): a policy that blocks scripts (AppLocker, a disabled `cmd.exe`) would otherwise close the launcher at every start, with no result to report.
2. Waits for the launcher's process to end, up to 15 minutes. After that it writes the result `timeout` and stops.
3. Runs `dotnet tool update` for the global tool, or with the `--tool-path` of the install, as the bootstrapper does (`DotNetTool`): from a folder whose `global.json` takes the newest SDK that is not a preview, with nuget.org alone, then once more with the user's NuGet config when that failed. The output goes to `update.log`.
4. On Linux, after a failure, links the command to the old version again: the SDK puts it back as an apphost of a DLL that a tool of one RID doesn't have.
5. Writes the exit code to `result`, then starts the launcher again through its command, with the same arguments. On macOS it opens the menu entry's bundle when there is one, so that the Dock shows the launcher. The command starts the version that is installed then: the new one, or the old one after a failure, which reports it.

## 6.x launchers: file swap

```mermaid
flowchart TD
    Start["SelfUpdater.SelfUpdate"]
    Updates["FindUpdatesAsync"]
    Choose["Chosen package: the first 'checkpoint',<br/>otherwise the newest"]
    Reinstall["Current version below its<br/>'reinstall-below'?"]
    DL["Download its setup<br/>('setup' URL)"]
    RunInstaller["Release launcher.lock,<br/>start installer,<br/>Environment.Exit(0)"]
    Show["Show SelfUpdateWindow<br/>(modal, locked)"]
    Install["store.InstallPackage(launcher package)"]
    Swap["Move current files to .old,<br/>copy new files from tools/"]
    Restart["RestartApplication<br/>(append /UpdateTargets)"]
    Skip["Return, continue normal startup"]

    Start --> Updates --> Choose
    Choose -- "no candidate" --> Skip
    Choose --> Reinstall
    Reinstall -- "yes" --> DL --> RunInstaller
    Reinstall -- "no" --> Show --> Install --> Swap --> Restart
```

If the current version is below the chosen package's `reinstall-below`, the launcher installs its setup (Windows only). Otherwise it swaps its files. The rules only apply to the candidates the pre-release filter kept: a pre-release that needs a reinstall only reaches the users who opted in, with its own setup.

### File swap

1. A `SelfUpdateWindow` is shown modally on top of the main window; `LockWindow()` disables its close button for the duration.
2. `NugetStore.InstallPackage` downloads the package.
3. `package.GetFiles()` is filtered to entries under `tools/` (must match the layout in [Stride.Launcher.nuspec](../../sources/launcher/Stride.Launcher/Stride.Launcher.nuspec) — `<file src="Stride.Launcher.exe" target="tools" />`).
4. Each target file (the launcher exe, its `.config`, and everything in `tools/`) is first moved to `<file>.old`, then replaced. If any copy throws, every `.old` is rolled back. The running exe's `.old` can't be deleted yet: the new launcher deletes it (and the `.config.old`) when its own update check starts.
5. `store.PurgeCache()` clears NuGet's stream cache so subsequent launches don't reopen the old package.
6. `RestartApplication` adds `/UpdateTargets` to `args`, releases `Launcher.Mutex`, starts a new process with `UseShellExecute = true`, and calls `Environment.Exit(0)`.

Both the reinstall and the file-swap paths must release `Launcher.Mutex` before spawning the replacement process — otherwise the newly-started launcher would hit `ServerAlreadyRunning` and bail out. Every `Process.Start` call in `SelfUpdater` is immediately preceded by `Launcher.Mutex?.Dispose()`.

### Failure modes

- **HTTP failure in a reinstall.** Shows a `MessageBox` with `Strings.NewVersionDownloadError`; the launcher keeps running against the old version.
- **Partial file swap.** `.old` files are renamed back and the exception is re-thrown. `SelfUpdateWindow.ForceClose()` drops the modal, then `MainViewModel.FetchOnlineData` shows the full error (with `LogMessages`).
- **No network at all.** `FetchOnlineData`'s catch swallows `HttpRequestException` so the launcher still starts in offline mode. Any other failure calls `Environment.Exit(1)` — the product decision is that running against a known-broken launcher is worse than not running.

### The migration to the tool

The migration package, `Stride.Launcher` 6.0.10, is the last package of this kind (see [packaging.md](packaging.md#the-migration-package)). Its `tools/Stride.Launcher.exe` is the bootstrapper, and its rules are `update: checkpoint setup=<StrideSetup-6.0.9.exe>`.

- **6.x launchers** take it before any newer package (`checkpoint`), and swap their exe for it as for any update. The bootstrapper starts at the same path, with `/UpdateTargets`, which it ignores. It deletes the `.old` files of the swap, installs the .NET SDK when needed and the tool, then starts the tool. The tool then runs the setup it carries: per-user silently, per-machine after a question and UAC. That run replaces the 6.x entry in Add/Remove Programs and removes the write access that 6.x gives every user on its folder. A user who says no is asked again only for a newer setup.
- **5.x launchers** take `6.0.1-req` first, then the migration package as 6.x launchers.
- **4.x launchers** install `StrideSetup-6.0.9.exe` (`force-reinstall:`), whose launcher then takes the migration package. No reinstall path can run an MSI: they all save the download as an `.exe`.

`release-launcher.yml` pushes it once, with `migration-package`, after nuget.org lists the tool: the bootstrapper installs the tool's latest version. See [packaging.md](packaging.md#building).

### Launchers before 6.0.1

Older launchers don't read the `update:` line. They read two older mechanisms, which the packages keep for them:

- **`force-reinstall: 5.0.1 <setup>`**: the updater takes the newest package that has this line. Launchers below 5.0.1 install its setup. Every package up to the migration package has it with `5.0.1`, which rescues the 4.x launchers (the 5.x packages point to a URL that no longer exists). The tool packages don't, so the newest one with it is the migration package, which names `StrideSetup-6.0.9.exe`.
- **`-req` versions**: the updater takes the first `-req` version above it before any other one. These launchers have no pre-release filter, so `6.0.1-req` on NuGet (the same exe as 6.0.1) takes them to 6.0.1 before they see a pre-release. The exe says 6.0.1, so they don't update again to 6.0.1. It must stay listed: newer versions don't publish a `-req`.

## Testing

The choice of an update is unit-tested in `SelfUpdaterTests`, the failed-update offer in `FailedUpdateTests`, and the scripts and menu entries in `ToolModeTests`. End to end:

1. Pack the tool twice, e.g. with `-p:VersionSuffix=beta1` then `beta2` (`PackageLauncherTool`, see [packaging.md](packaging.md#building)), into a local feed.
2. Install the older one with `dotnet tool install Stride.Launcher --tool-path <folder> --add-source <feed> --version <older>`, under a user (or `HOME`) whose NuGet config has the feed, with "Receive launcher pre-releases" on.
3. Start `<folder>/stride-launcher`: it updates to the newer one and comes back. Without one of the newer version's RID packages in the feed, the update fails, and the old version reports it.

For the migration, put the migration package (`PackageLauncher`) and the tool packages in the feed, and start a 6.x launcher. For a 6.x reinstall, pack with `UpdateRules=reinstall-below=<version> setup=<url>` and host the setup on a local HTTP server.
