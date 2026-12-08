# Packaging & Distribution

The launcher ships as a [.NET tool](#the-net-tool), and on Windows as a setup that installs its bootstrapper (for first installs). A last package of the old kind, the [migration package](#the-migration-package), moves the 6.x launchers to the tool. This file describes what is produced, where it comes from, and how versions are set.

## Artifacts

```mermaid
flowchart LR
    src["sources/launcher/Stride.Launcher/"]
    tool["Stride.Launcher 7.x + Stride.Launcher.&lt;rid&gt;<br/>(.NET tool)"]
    boot["sources/launcher/Stride.Launcher.Bootstrapper/"]
    bootexe["Stride.Launcher.exe<br/>(bootstrapper, NativeAOT, per RID)"]
    setup["StrideSetup-&lt;rid&gt;.msi<br/>(Advanced Installer)"]
    migration["Stride.Launcher 6.0.99<br/>(migration package, tools/Stride.Launcher.exe)"]

    src --> tool
    boot --> bootexe
    bootexe --> setup
    setup -- "carried by the Windows packages" --> tool
    bootexe -- "x64" --> migration
```

| Artifact | Source | Consumed by |
|---|---|---|
| The tool packages | [Stride.Launcher.csproj](../../sources/launcher/Stride.Launcher/Stride.Launcher.csproj) with `-p:StrideLauncherTool=true` | `dotnet tool install` and `update`, the bootstrapper |
| The migration package, `Stride.Launcher.6.0.99.nupkg` | [Stride.Launcher.nuspec](../../sources/launcher/Stride.Launcher/Stride.Launcher.nuspec), packed by [Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets) | `SelfUpdater` of the 6.x launchers, which swap their exe for it |
| `Stride.Launcher.exe`, the bootstrapper | [Stride.Launcher.Bootstrapper](../../sources/launcher/Stride.Launcher.Bootstrapper), published for `win-x64` and `win-arm64` | `StrideSetup-<rid>.msi` |
| `StrideSetup-<rid>.msi` | [Setup/setup.aip](../../sources/launcher/Setup/setup.aip) | End users (first install), winget, and the Windows packages of the tool, which install it |

The launcher itself has no prerequisites. The ones Game Studio needs are installed per Stride version, by `Bin\Prerequisites\install-prerequisites.exe` inside that version's package.

## Versions

The versions are in [Stride.Launcher.Version.props](../../sources/launcher/Stride.Launcher/Stride.Launcher.Version.props). A pre-release adds `-p:VersionSuffix=beta1` to the tool and the migration package (alpha, beta, preview or rc, numbered 1 to 9: NuGet compares `beta10` before `beta2`).

- **The tool.** `StrideLauncherToolVersion`, bumped for each release. The tool compares its `AssemblyInformationalVersion` against NuGet.
- **The migration package.** `StrideLauncherVersion`, read from the `<version>` element of [Stride.Launcher.nuspec](../../sources/launcher/Stride.Launcher/Stride.Launcher.nuspec): 6.0.99. It is also the `Version` of a build of the launcher without `-p:StrideLauncherTool=true`, which only developers run.
- **StrideSetup.** `StrideLauncherBootstrapperVersion` in the same file, without a suffix. It is the bootstrapper's file version, the MSI's ProductVersion and the version Add/Remove Programs shows (`StrideVersion` property). The tool runs the setup it carries when it is newer than the installed one, so bump it only when the bootstrapper or `Setup` changes.
- **The setup's ProductCode** is a name-based UUID of its version and RID ([GetStrideSetupVersion.cs](../../sources/sdk/Stride.Build.Tasks/GetStrideSetupVersion.cs)): a new one for each version and architecture (an MSI major upgrade), the same one when a version is built again.
- **6.x setups.** They installed the self-contained launcher, with the MSI version `major.minor.(patch * 100 + rank)` of the launcher version, the rank sorting pre-releases before their release: `6.0.9` was `6.0.999`. The first bootstrapper's setup, 7.0.0, upgrades them.

`_StrideLauncherVersions` prints the three versions, and rejects one that NuGet can't order, before anything is built.

The version values in the committed `setup.aip` are placeholders: `PackageInstaller` sets them on a copy per RID (`setup-generated-<rid>.aip`, git-ignored) and builds that.

## The migration package

[Stride.Launcher.nuspec](../../sources/launcher/Stride.Launcher/Stride.Launcher.nuspec) packs the last `Stride.Launcher` before the tool, 6.0.99. Its number leaves room for 6.0.x hotfixes until it is published: they sort below it, so their users still migrate. Once it is on nuget.org, every 6.x launcher takes it first (the oldest `checkpoint`), so a later 6.0.x would reach no one. Its `tools/Stride.Launcher.exe` is the `win-x64` bootstrapper: the 6.x launchers are x64 only.

```xml
<files>
    <file src="Stride.Launcher.exe" target="tools" />
</files>
```

Everything that must land next to the exe goes under `tools/`: `SelfUpdater.UpdateLauncherFiles` hard-codes `const string directoryRoot = "tools/"` and ignores anything outside it.

The `<description>` element is special: launchers read their update rules from it, the `update:` line from 6.0.1 and the `force-reinstall:` line before. Here the `update:` line is `checkpoint setup=<StrideSetup-6.0.9.exe>`, and the `force-reinstall:` line names the same setup. See [self-update.md](self-update.md#the-migration-to-the-tool).

## The .NET tool

From 7.0, the launcher is a framework-dependent .NET tool on the same package id, command `stride-launcher`. [Stride.Launcher.csproj](../../sources/launcher/Stride.Launcher/Stride.Launcher.csproj) packs it with `-p:StrideLauncherTool=true`, as a pointer package plus one package per RID:

| Package | Content |
|---|---|
| `Stride.Launcher` | `DotnetToolSettings.xml` only, a few KB: it names the RID packages. |
| `Stride.Launcher.<rid>`, for `win-x64`, `win-arm64`, `linux-x64` and `osx-arm64` | The launcher and its dependencies, with the native libraries of that RID only, about 25 MB. `dotnet tool install` downloads the package of the machine's RID. |

- The `.pdb` files of the native libraries (SkiaSharp, HarfBuzzSharp) stay out of every build of the launcher: they are about 100 MB per Windows RID.
- With `-p:StrideLauncherSetupDir=<folder>`, the Windows packages carry the setup of the bootstrapper for their architecture, `StrideSetup-<rid>.msi` of that folder, as `StrideSetup.msi` next to the launcher exe.
- The description has no `force-reinstall:` line, so launchers before 6.0.1 never see the tool. Its `update:` line has `reinstall-below=7.0.0` and no `setup=`, so 6.x launchers skip it too (see [self-update.md](self-update.md#update-rules)).

## Setup/

[Setup/setup.aip](../../sources/launcher/Setup/setup.aip) builds `StrideSetup-<rid>.msi`, for `win-x64` and `win-arm64`. It installs:

- `Stride.Launcher.exe`, the bootstrapper of that architecture.
- A "Stride Launcher" shortcut with `Launcher.ico`, directly in the Start menu (no folder), and one on the Desktop unless the user unchecks it.
- An Add/Remove Programs entry, "Stride Launcher" (`AI_PRODUCTNAME_ARP`).

`ProductName` stays "Stride": it names the install folder, the `Software\Stride` key and the entry's registry key.

### Per-user and per-machine

- Per-user by default (`ALLUSERS=2` and `MSIINSTALLPERUSER=1`): into `%LocalAppData%\Programs\Stride`, without administrator rights. `ALLUSERS=1` installs per-machine, into `C:\Program Files\Stride`, with UAC.
- Windows Installer only upgrades the products of the install's own context (`FindRelatedProducts`), so a per-user run over a per-machine install would add a second one. In both sequences, `STRIDE_KEEP_PER_MACHINE` switches to per-machine when `HKLM\Software\Stride\Path` exists and `HKCU\Software\Stride\Path` doesn't: every setup since 2018 writes its folder there, per-machine in the 32-bit view. The tool chooses the same way (`BootstrapperSetup.Choose`).

### Permissions

- The setup sets none: the install folder inherits those of Program Files or of the profile, where only administrators, SYSTEM and the profile's user can write. That is enough, as the bootstrapper never replaces its own files: the tool runs a newer setup instead.
- The 6.x setups gave `Everyone: Modify` on their folder. To get rid of it, the setup deletes the files in 6.x's `Cache`, `stride`, `Targets` and `Prerequisites` folders, then those folders and `APPDIR` when they are empty (`RemoveFile` rows, on install), and the folder is created again with inherited permissions. A file deeper in those folders keeps the folder, with its 6.x permissions.

### Upgrades

- `RemoveExistingProducts` runs right after `InstallInitialize`, so the removal of the older version is part of the install's transaction: a failed upgrade rolls back to the older version and its bootstrapper.
- The cost: Windows unpins the launcher from the taskbar when the upgrade removes the older version's shortcut (the Start menu pin stays). Removing the older version after `InstallExecute` would keep the pin, but would leave its apps-list entry and its shortcuts next to the new ones, since both versions share those components.

### Uninstall

- Uninstalling runs `Stride.Launcher.exe /uninstall` first: the bootstrapper passes it to the tool, which asks whether to also remove the installed Stride versions (see [versions.md](versions.md#uninstall-flow)), then removes the tool.
- Two custom actions run it: `Stride.exe`, with the launcher's dialogs, for Add/Remove Programs (basic UI, `UILevel = 3`), and `Stride.exe_quiet`, with `/uninstall /quiet`, when the MSI shows no dialog (`msiexec /qn` or `/qr`, `UILevel` 2 or 4), where a dialog would block the setup.
- The entry's `QuietUninstallString`, which `winget uninstall` runs, is `msiexec /x <ProductCode> /qr /norestart`. winget never elevates an uninstall, and only `/qr`, not `/qn`, lets Windows Installer show the UAC prompt (else error 1730). `/norestart` keeps it from restarting the machine when files are in use.

### Published files

- The build names the setups `StrideSetup-win-x64.msi` and `StrideSetup-win-arm64.msi`, in `bin\launcher-setup\`. They are published once per bootstrapper version, on the GitHub release `launcher-setup/<version>`, and the website, winget and every tool release use those files.
- The 6.x setups were `StrideSetup-<version>.exe`, on the GitHub release `launcher/<version>`. The older launchers that must reinstall still download `StrideSetup-6.0.9.exe` (`setup=` and `force-reinstall:`): they save the download as an `.exe`, so they can't run an MSI.
- The website's download links are `links.stride-download-url` (x64) and `links.stride-download-url-arm64` in `_data/site.json` of [stride-website](https://github.com/stride3d/stride-website). On a release (not a pre-release), `release-launcher.yml` points them to the new MSIs and pushes to stride-website master, with the token of the `stride-release` app, which is installed there too.
- The links go live with the next deploy of the site, a manual run on master: `gh workflow run stride-website-release-azure.yml -R stride3d/stride-website --ref master`.

## Building

The targets are in [Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets), run through [package.proj](../../build/package.proj), which imports it. The setup needs Advanced Installer 24.2.1:

```
dotnet msbuild build\package.proj -t:FullBuildLauncher -p:StrideSign=false [-p:VersionSuffix=beta1]
```

`FullBuildLauncher` publishes the bootstrapper for both RIDs (`BuildLauncherBootstrapper`, NativeAOT: it needs the MSVC linker and its ARM64 tools) and builds its setups (`PackageInstaller`) into `bin\launcher-setup\`. Then it packs the tool with those setups (`PackageLauncherTool`) into `bin\launcher-tool\`, and the migration package (`PackageLauncher`) into `bin\launcher\`. `_StrideLauncherVersions` only prints the versions, without Advanced Installer.

`PackageLauncherTool` packs and signs the [.NET tool](#the-net-tool) into `bin\launcher-tool\`, without Advanced Installer. The projects it references don't pack themselves there (`StrideSkipAutoPack`), and the pack fails when another package is in that folder. With `-p:StrideLauncherSetupDir=bin\launcher-setup`, its Windows packages carry the setups:

```
dotnet msbuild build\package.proj -t:PackageLauncherTool -p:StrideSign=false [-p:StrideLauncherSetupDir=<folder>]
```

Releases go through [release-launcher.yml](../../.github/workflows/release-launcher.yml) (manual run, optional `version-suffix` and `migration-package`):

1. The setups: when the `launcher-setup/<bootstrapper version>` release exists, the run takes its MSIs. Otherwise it builds them and creates that release, as a pre-release on a pre-release run; the next release of the tool marks it as released.
   - A deploy stops when the bootstrapper or `Setup` changed since that release: bump `StrideLauncherBootstrapperVersion`.
   - A change of `Stride.DotNetEnvironment` alone only gets a warning: it is usually for the tool, and a new setup costs per-machine installs a UAC prompt. With the migration package, whose bootstrapper the run builds, it stops too.
2. The tool, packed with those MSIs: a `launcher/<tool version>` GitHub release with the notes, then NuGet.org. The RID packages go first, and the pointer package once nuget.org serves them, so that `dotnet tool install` never finds a pointer without its RID packages.
3. With `migration-package`, once: the migration package, after nuget.org lists the tool, since the bootstrapper installs the tool's latest version. It goes with a release of the tool, or in a later run on the same launcher sources: the version check then lets the released `launcher/<tool version>` through, NuGet skips the tool packages it has, and the release notes stay.

If the deploy fails, e.g. on the NuGet push, use "Re-run failed jobs": the deploy runs again with the same build, an existing setups release gets the same MSIs again, and NuGet skips the packages it already has. "Re-run all jobs" stops at the version check, as the `launcher/<tool version>` tag exists.

On Linux and macOS there is no installer: users install the tool with `dotnet tool install -g Stride.Launcher`, or `stride launcher`, which does it, and the launcher writes its menu entry at its first start (see [cross-platform.md](cross-platform.md#menu-entries)).

## Testing the setup

Test a change of the bootstrapper or `Setup/` in Windows Sandbox, with the helpers of its [launcher jobs](../../build/tools/sandbox/README.md#launcher-jobs).

1. Build the setups unsigned into a folder of their own, then pack a tool that carries them, with a version above the one on nuget.org:

   ```
   dotnet msbuild build\package.proj -t:PackageInstaller -p:StrideSign=false -p:StrideLauncherSetupDir=<setups>
   dotnet msbuild build\package.proj -t:PackageLauncherTool -p:StrideSign=false -p:StrideLauncherSetupDir=<setups> -p:StrideLauncherToolVersion=7.0.9 -p:StrideLauncherToolPackageDir=<feed>
   ```

   The tool runs the setup it carries only when it is newer than the installed one: `StrideLauncherBootstrapperVersion` must be above the released setup.
2. Put the setups, the feed and the previous released setup (GitHub release `launcher-setup/<version>`) in the work folder of the sandbox.
3. Run each case in a fresh sandbox. Install with `msiexec /i <msi> /qn /l*v <log>`, as the tool and winget do, with `ALLUSERS=2 MSIINSTALLPERUSER=1` for per-user or `ALLUSERS=1` for per-machine. Jobs run as an administrator, so there is no UAC prompt.

| Case | Steps |
|---|---|
| Upgrade | The released setup, then the new one over it, per-user and per-machine |
| Fresh install | The new setup alone, then a start from the Start menu: the bootstrapper installs .NET and the tool from nuget.org |
| Self-update | The released setup and its tool, then a NuGet config with `<feed>` and a start: the tool updates to 7.0.9, which runs the new setup |
| Pins | Pin the launcher to Start and the taskbar, then upgrade. Windows refuses to pin from a script: pin from the Start search pane, with clicks |
| Quiet uninstall | Start the launcher, then `msiexec /x <ProductCode> /qn`, or `/qr` as winget does |

After each case, check:

- Apps has one entry, with the new name and version, per-user (`HKCU`) or per-machine (`HKLM`). No entry of the older version is left.
- The shortcuts have the expected names and places, and point to the installed `Stride.Launcher.exe`.
- The Start pin stays. The taskbar pin goes with the older shortcut (see [Upgrades](#upgrades)).
- After the quiet uninstall: no launcher runs, the tool is removed, and the Stride versions are kept.
