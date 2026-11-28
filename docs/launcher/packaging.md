# Packaging & Distribution

The launcher ships as a NuGet package (for self-updates) and as a Windows installer (for first installs). This file describes what is produced, where it comes from, and how versions are set.

## Artifacts

```mermaid
flowchart LR
    src["sources/launcher/Stride.Launcher/"]
    exe["Stride.Launcher.exe<br/>(self-contained single file)"]
    nupkg["Stride.Launcher.nupkg<br/>(NuGet, tools/Stride.Launcher.exe)"]
    setup["StrideSetup.exe<br/>(Advanced Installer)"]

    src --> exe
    exe --> nupkg
    exe --> setup
```

| Artifact | Source | Consumed by |
|---|---|---|
| `Stride.Launcher.exe` | `dotnet publish` with [FolderProfile.pubxml](../../sources/launcher/Stride.Launcher/Properties/PublishProfiles/FolderProfile.pubxml) | `Stride.Launcher.nuspec` and `StrideSetup.exe` |
| `Stride.Launcher.nupkg` | [Stride.Launcher.nuspec](../../sources/launcher/Stride.Launcher/Stride.Launcher.nuspec), packed by [Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets) | `SelfUpdater`, for in-place updates |
| `StrideSetup.exe` | [Setup/setup.aip](../../sources/launcher/Setup/setup.aip) | End users (first install), and launchers that must reinstall |

The exe is self-contained and single-file: it needs no .NET install and no VC++ runtime. On first start it unpacks its content to `%TEMP%\.net\Stride.Launcher\`. Only PDBs stay outside the exe, so `tools/Stride.Launcher.exe` is the whole package.

The launcher itself has no prerequisites. The ones Game Studio needs are installed per Stride version, by `Bin\Prerequisites\install-prerequisites.exe` inside that version's package.

## Versions

The version is set in one place: the `<version>` element of [Stride.Launcher.nuspec](../../sources/launcher/Stride.Launcher/Stride.Launcher.nuspec). A pre-release adds `-p:VersionSuffix=beta1` (alpha, beta, preview or rc, numbered 1 to 9: NuGet compares `beta10` before `beta2`).

[Stride.Launcher.Version.props](../../sources/launcher/Stride.Launcher/Stride.Launcher.Version.props) reads it and appends the suffix, into `StrideLauncherVersion`, for the following. The [.NET tool](#the-net-tool) has its own version, `StrideLauncherToolVersion` in the same file, with the same suffix.

- **Launcher exe.** [Stride.Launcher.csproj](../../sources/launcher/Stride.Launcher/Stride.Launcher.csproj) uses it as its `Version`. `SelfUpdater` compares the exe's `AssemblyInformationalVersion` against NuGet.
- **NuGet package.** [Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets) packs it with the version `$(StrideLauncherVersion)`. It also fills the update lines of the description: `$SetupUrl$`, the package's setup on its GitHub release, and `$UpdateRules$` (see [self-update.md](self-update.md#update-rules)).
- **StrideSetup.** An MSI version is numbers only, so the `GetStrideSetupVersion` task ([Setup/GetStrideSetupVersion.cs](../../sources/launcher/Setup/GetStrideSetupVersion.cs)) maps the launcher version to `major.minor.(patch * 100 + rank)`. The rank sorts pre-releases before their release: alpha 11-19, beta 31-39, preview 51-59, rc 71-79, release 99. For example, `6.1.0-beta1` is `6.1.31` and `6.1.0` is `6.1.99`. The ProductCode is a name-based UUID of the launcher version: a new one for each version (MSI major upgrade), the same one when a version is built again. The real version (`StrideVersion` property) is what Add/Remove Programs shows.

The version values in the committed `setup.aip` are placeholders: `PackageInstaller` sets them on a copy (`setup-generated.aip`, git-ignored) and builds that.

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

[Setup/setup.aip](../../sources/launcher/Setup/setup.aip) builds `StrideSetup.exe`. It installs:

- `Stride.Launcher.exe`.
- A Start menu shortcut with `Launcher.ico`.
- The Add/Remove Programs entry. Uninstalling runs `Stride.Launcher.exe /uninstall` first, which asks whether to also remove the installed Stride versions (see [versions.md](versions.md#uninstall-flow)). Two custom actions run it: `Stride.exe` with an interactive UI (Add/Remove Programs: `msiexec /x`, basic UI, `UILevel = 3`), and `Stride.exe_quiet` with `/uninstall /quiet` when the MSI shows no dialog (`UILevel = 2`, `msiexec /qn`, or `UILevel = 4`, `msiexec /qr`), where a launcher dialog would block the setup. The entry's `QuietUninstallString` (what `winget uninstall` runs) is `msiexec /x <ProductCode> /qr /norestart`: winget never elevates an uninstall, and with `/qn` Windows Installer can't show the UAC prompt (error 1730 from a non-admin terminal), while `/qr` shows it and only a progress window. `/norestart` keeps Windows Installer from restarting the machine when files are in use.

The build names the setup `StrideSetup-<version>.exe` (e.g. `StrideSetup-6.0.1.exe`), which goes to the GitHub release (`launcher/<version>`). A launcher that must reinstall downloads it from there (`setup=` of the update rules). The download button of the website is `links.stride-download-url` in `_data/site.json` of the [stride-website](https://github.com/stride3d/stride-website) repository: on a release (not a pre-release), `release-launcher.yml` points it to the new setup and pushes to stride-website master with the `stride-release` app's token (the app is installed on stride-website too). The site is deployed from its `release` branch, so the button changes with the next website release; to change it before, cherry-pick that commit to `release`.

## Building

The targets are in [Stride.Launcher.Release.targets](../../sources/launcher/Stride.Launcher.Release.targets), run through [package.proj](../../build/package.proj), which imports it. The setup needs Advanced Installer 22.0:

```
msbuild build\package.proj /t:FullBuildLauncher /p:StrideSign=false [/p:VersionSuffix=beta1]
```

`FullBuildLauncher` publishes the exe (`BuildLauncher`), packs the nupkg (`PackageLauncher`) and builds the setup (`PackageInstaller`), all into `bin\launcher\`. `_StrideSetupVersion` only prints the computed versions, without Advanced Installer.

`PackageLauncherTool` packs and signs the [.NET tool](#the-net-tool) into `bin\launcher-tool\`, without Advanced Installer:

```
dotnet msbuild build\package.proj -t:PackageLauncherTool -p:StrideSign=false [-p:StrideLauncherSetupDir=<folder>]
```

Releases go through [release-launcher.yml](../../.github/workflows/release-launcher.yml) (manual run, optional `version-suffix` and `checkpoint`). It creates a `launcher/<version>` GitHub release with the setup (a pre-release is marked as one), then pushes the nupkg to NuGet.org, whose update lines point to that setup. It also packs the tool, and uploads its packages as an artifact of the run without pushing them.

If the deploy fails, e.g. on the NuGet push, use "Re-run failed jobs": the deploy runs again with the same build, the existing GitHub release gets the setup again, and NuGet skips the packages it already has. "Re-run all jobs" stops at the version check, as the `launcher/<version>` tag exists.

On Linux and macOS there is no installer: the launcher is run from a `dotnet publish -r linux-x64 --self-contained` output.
