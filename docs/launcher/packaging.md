# Packaging & Distribution

The launcher ships as a NuGet package (for self-updates), as a [.NET tool](#the-net-tool), and on Windows as a setup that installs its bootstrapper (for first installs). This file describes what is produced, where it comes from, and how versions are set.

## Artifacts

```mermaid
flowchart LR
    src["sources/launcher/Stride.Launcher/"]
    exe["Stride.Launcher.exe<br/>(self-contained single file)"]
    nupkg["Stride.Launcher.nupkg<br/>(NuGet, tools/Stride.Launcher.exe)"]
    boot["sources/launcher/Stride.Launcher.Bootstrapper/"]
    bootexe["Stride.Launcher.exe<br/>(bootstrapper, NativeAOT, per RID)"]
    setup["StrideSetup-&lt;rid&gt;.msi<br/>(Advanced Installer)"]

    src --> exe
    exe --> nupkg
    boot --> bootexe
    bootexe --> setup
```

| Artifact | Source | Consumed by |
|---|---|---|
| `Stride.Launcher.exe` | `dotnet publish` with [FolderProfile.pubxml](../../sources/launcher/Stride.Launcher/Properties/PublishProfiles/FolderProfile.pubxml) | `Stride.Launcher.nuspec` |
| `Stride.Launcher.nupkg` | [Stride.Launcher.nuspec](../../sources/launcher/Stride.Launcher/Stride.Launcher.nuspec), packed by [Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets) | `SelfUpdater`, for in-place updates |
| `Stride.Launcher.exe`, the bootstrapper | [Stride.Launcher.Bootstrapper](../../sources/launcher/Stride.Launcher.Bootstrapper), published for `win-x64` and `win-arm64` | `StrideSetup-<rid>.msi` |
| `StrideSetup-<rid>.msi` | [Setup/setup.aip](../../sources/launcher/Setup/setup.aip) | End users (first install), winget, and the Windows packages of the tool, which install it |

The exe is self-contained and single-file: it needs no .NET install and no VC++ runtime. On first start it unpacks its content to `%TEMP%\.net\Stride.Launcher\`. Only PDBs stay outside the exe, so `tools/Stride.Launcher.exe` is the whole package.

The launcher itself has no prerequisites. The ones Game Studio needs are installed per Stride version, by `Bin\Prerequisites\install-prerequisites.exe` inside that version's package.

## Versions

The version is set in one place: the `<version>` element of [Stride.Launcher.nuspec](../../sources/launcher/Stride.Launcher/Stride.Launcher.nuspec). A pre-release adds `-p:VersionSuffix=beta1` (alpha, beta, preview or rc, numbered 1 to 9: NuGet compares `beta10` before `beta2`).

[Stride.Launcher.Version.props](../../sources/launcher/Stride.Launcher/Stride.Launcher.Version.props) reads it and appends the suffix, into `StrideLauncherVersion`, for the following. The [.NET tool](#the-net-tool) has its own version, `StrideLauncherToolVersion` in the same file, with the same suffix.

- **Launcher exe.** [Stride.Launcher.csproj](../../sources/launcher/Stride.Launcher/Stride.Launcher.csproj) uses it as its `Version`. `SelfUpdater` compares the exe's `AssemblyInformationalVersion` against NuGet.
- **NuGet package.** [Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets) packs it with the version `$(StrideLauncherVersion)`. It also fills the update lines of the description: `$SetupUrl$`, the package's setup on its GitHub release, and `$UpdateRules$` (see [self-update.md](self-update.md#update-rules)).
- **StrideSetup.** Its version is the bootstrapper's own, `StrideLauncherBootstrapperVersion` in the same file, without a suffix. It is the bootstrapper's file version, the MSI's ProductVersion and the version Add/Remove Programs shows (`StrideVersion` property). The tool compares it with the installed one to decide whether to run the setup it carries, so bump it only when the bootstrapper changes. The ProductCode is a name-based UUID of that version and the RID (the `GetStrideSetupVersion` task, [Setup/GetStrideSetupVersion.cs](../../sources/launcher/Setup/GetStrideSetupVersion.cs)): a new one for each version and architecture (MSI major upgrade), the same one when a version is built again.
- **6.x setups.** They installed the self-contained launcher, with the MSI version `major.minor.(patch * 100 + rank)` of the launcher version (`GetStrideSetupVersion`), the rank sorting pre-releases before their release: `6.0.9` was `6.0.999`. The first bootstrapper's setup, 7.0.0, upgrades them. `_StrideSetupVersion` still computes it, to reject a launcher version that NuGet or MSI can't order.

The version values in the committed `setup.aip` are placeholders: `PackageInstaller` sets them on a copy per RID (`setup-generated-<rid>.aip`, git-ignored) and builds that.

## Stride.Launcher.nuspec

```xml
<files>
    <file src="Stride.Launcher.exe" target="tools" />
</files>
```

Everything that must land next to the exe goes under `tools/`: `SelfUpdater.UpdateLauncherFiles` hard-codes `const string directoryRoot = "tools/"` and ignores anything outside it.

The `<description>` element is special: launchers read their update rules from it, the `update:` line from 6.0.1 and the `force-reinstall:` line before. See [self-update.md](self-update.md#update-rules). Launchers already installed read these lines; do not remove them.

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
- A Start menu shortcut with `Launcher.ico`.
- The Add/Remove Programs entry. Uninstalling runs `Stride.Launcher.exe /uninstall` first: the bootstrapper passes it to the tool, which asks whether to also remove the installed Stride versions (see [versions.md](versions.md#uninstall-flow)), then removes the tool. Two custom actions run it: `Stride.exe` with an interactive UI (Add/Remove Programs: `msiexec /x`, basic UI, `UILevel = 3`), and `Stride.exe_quiet` with `/uninstall /quiet` when the MSI shows no dialog (`UILevel = 2`, `msiexec /qn`, or `UILevel = 4`, `msiexec /qr`), where a launcher dialog would block the setup. The entry's `QuietUninstallString` (what `winget uninstall` runs) is `msiexec /x <ProductCode> /qr /norestart`: winget never elevates an uninstall, and with `/qn` Windows Installer can't show the UAC prompt (error 1730 from a non-admin terminal), while `/qr` shows it and only a progress window. `/norestart` keeps Windows Installer from restarting the machine when files are in use.

It installs per-user by default (`ALLUSERS=2` and `MSIINSTALLPERUSER=1`): into `%LocalAppData%\Programs\Stride`, without administrator rights. `ALLUSERS=1` installs per-machine, into `C:\Program Files\Stride`, with UAC. No folder is writable by every user: the bootstrapper never replaces its own files, the tool runs a newer setup instead. Windows Installer upgrades only the products of the install's own context (`FindRelatedProducts`), so a per-user run over a per-machine install would add a second one. Before it, in both sequences, `STRIDE_KEEP_PER_MACHINE` switches to per-machine when `HKLM\Software\Stride\Path` exists and `HKCU\Software\Stride\Path` doesn't: every setup since 2018 writes its folder there, per-machine in the 32-bit view. That is the tool's choice too (`BootstrapperSetup.Choose`): per-user first.

The build names the setups `StrideSetup-win-x64.msi` and `StrideSetup-win-arm64.msi`, in `bin\launcher-setup\`. The 6.x setups were `StrideSetup-<version>.exe` (e.g. `StrideSetup-6.0.1.exe`), on the GitHub release (`launcher/<version>`). A launcher that must reinstall downloads it from there (`setup=` of the update rules). The download button of the website is `links.stride-download-url` in `_data/site.json` of the [stride-website](https://github.com/stride3d/stride-website) repository: on a release (not a pre-release), `release-launcher.yml` points it to the new setup and pushes to stride-website master with the `stride-release` app's token (the app is installed on stride-website too). The site is deployed from its `release` branch, so the button changes with the next website release; to change it before, cherry-pick that commit to `release`.

## Building

The targets are in [Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets), run through [package.proj](../../build/package.proj), which imports it. The setup needs Advanced Installer 22.0:

```
msbuild build\package.proj /t:FullBuildLauncher /p:StrideSign=false [/p:VersionSuffix=beta1]
```

`FullBuildLauncher` publishes the exe (`BuildLauncher`) and packs the nupkg (`PackageLauncher`) into `bin\launcher\`. Then it publishes the bootstrapper for both RIDs (`BuildLauncherBootstrapper`, NativeAOT: it needs the MSVC linker and its ARM64 tools) and builds its setups (`PackageInstaller`) into `bin\launcher-setup\`. `_StrideSetupVersion` only prints the computed versions, without Advanced Installer.

`PackageLauncherTool` packs and signs the [.NET tool](#the-net-tool) into `bin\launcher-tool\`, without Advanced Installer. With `-p:StrideLauncherSetupDir=bin\launcher-setup`, its Windows packages carry the setups:

```
dotnet msbuild build\package.proj -t:PackageLauncherTool -p:StrideSign=false [-p:StrideLauncherSetupDir=<folder>]
```

Releases go through [release-launcher.yml](../../.github/workflows/release-launcher.yml) (manual run, optional `version-suffix` and `checkpoint`). It creates a `launcher/<version>` GitHub release with the setup (a pre-release is marked as one), then pushes the nupkg to NuGet.org, whose update lines point to that setup. It also packs the tool, and uploads its packages as an artifact of the run without pushing them.

If the deploy fails, e.g. on the NuGet push, use "Re-run failed jobs": the deploy runs again with the same build, the existing GitHub release gets the setup again, and NuGet skips the packages it already has. "Re-run all jobs" stops at the version check, as the `launcher/<version>` tag exists.

On Linux and macOS there is no installer: the launcher is run from a `dotnet publish -r linux-x64 --self-contained` output.
