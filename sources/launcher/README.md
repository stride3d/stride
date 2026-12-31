Stride Launcher & CLI
=====================

User-facing entry points to a Stride install:

- **Stride.Cli** — the cross-platform `stride` command-line tool (a `dotnet tool`): install Stride versions and create, build, and manage projects.
- **Stride.Launcher** — the [Avalonia](https://avaloniaui.net/) launcher/installer application that manages installed Stride versions and launches Game Studio.

# Launcher

The launcher is the entry point that end users run after installing Stride. It manages the installed Stride versions (download, update, uninstall), exposes recent projects, VSIX extensions for Visual Studio, release notes, news, and documentation, and finally starts the selected version of Game Studio.

It is an [Avalonia](https://avaloniaui.net/) MVVM application for `net10.0`, distributed as a .NET tool (`Stride.Launcher`, command `stride-launcher`) on Windows, Linux and macOS. On Windows, an [Advanced Installer](https://www.advancedinstaller.com/) setup (`StrideSetup`, for first installs) installs a small bootstrapper that installs a .NET SDK and the tool when they are missing, then starts it. Users of the CLI start it with `stride launcher`.

## Project layout

```
sources/launcher/
├── Stride.Cli/                      Cross-platform `stride` dotnet tool
├── Stride.Launcher/                 Avalonia MVVM application, packed as the .NET tool
├── Stride.Launcher.Bootstrapper/    Windows bootstrapper (NativeAOT) that the setup installs
├── Stride.Launcher.Tests/           Launcher unit tests
├── Setup/                           Advanced Installer project producing StrideSetup
└── Stride.Launcher.Release.targets  Release build (bootstrapper, StrideSetup, .NET tool), imported by build/package.proj
```

See [docs/launcher/](../../docs/launcher/) for contributor-oriented documentation on the launcher's internals.

## Release build

Pack the launcher as a .NET tool (a pointer package plus one package per RID) into `bin\launcher-tool\`:

```
dotnet msbuild build\package.proj -t:PackageLauncherTool -p:StrideSign=false [-p:VersionSuffix=beta1]
```

On Windows, with Advanced Installer 24.2.1 and the MSVC linker, build everything: the bootstrapper and its setups, then the tool with the setups in its Windows packages:

```
msbuild build\package.proj /t:FullBuildLauncher /p:StrideSign=false [/p:VersionSuffix=beta1]
```

Releases go through [release-launcher.yml](../../.github/workflows/release-launcher.yml). See [docs/launcher/packaging.md](../../docs/launcher/packaging.md) for the details.

## From the .NET CLI (cross-platform)

To build and run the launcher application:

```
dotnet run --project sources/launcher/Stride.Launcher/Stride.Launcher.csproj
```

Run that way, it is not the tool, and it doesn't update itself. To try the tool, install a package of `bin\launcher-tool\` with `dotnet tool install Stride.Launcher --tool-path <folder> --add-source bin\launcher-tool --version <version>`.

## From Visual Studio / Rider

Open `sources/launcher/Stride.Launcher.slnx` (or `sources/launcher/Stride.Launcher/Stride.Launcher.csproj`) and build the `Stride.Launcher` project. Set it as the startup project to launch it under the debugger.

# CLI (`stride`)

Install the published tool, install an engine, then create a project:

```bash
dotnet tool install -g Stride.Cli
stride sdk install            # install the latest Stride engine
stride new game -n MyGame     # `stride new` with no template lists what's available
```

Command groups:

- `stride sdk <list|install|uninstall|update>` — manage installed Stride engine versions. `stride sdk install --run <run-id>` installs the packages a GitHub Actions run built (the `stride-packages-<version>` artifact of a Release or Nightly run, from `stride3d/stride` unless `--repo` names another repository), to test them before they are published. Its download needs a GitHub token, from `GH_TOKEN`, `GITHUB_TOKEN` or the login of `gh`. The download is a source of that install only, not added to the NuGet.config, and the packages it has are installed from it, even when another source (a dev feed such as `nugetdev`) has a package of the same version. Every package of the run's version goes into the NuGet cache, also those only games use (`Stride.Audio`, `Stride.Physics`...), so that their restores find them. `stride sdk uninstall <version>` removes them afterwards, with every other Stride package of that version that no other installed version uses; so does removing the version in the launcher. A package of its own version (`Stride.CrashReporter`, the content templates) comes from the run only when its number is neither installed nor published: otherwise the installed or published copy is used, as by any install, and the install lists the ones it took from the run.
- `stride new` — create a project from a template, or add an asset pack (`stride-pack-*`) to the package around the current folder, in the folders it lists, from that project's version and without upgrading it. A pack replaces files of the package only with `--force`. The packages the pack requires are added to that project, when it does not reference them yet, and printed; with `-o`, or in a project whose versions are managed centrally, they are only printed.
- `stride upgrade` — move a project to a newer installed engine (4.4.0+). It chooses the version, and so the Asset Compiler that upgrades: its other options go to that Asset Compiler, which lists them (`upgrade --list-options`, kept per compiler under `stride/cli/asset-compiler-options` in the local application data). `stride upgrade --help` shows them, and they complete on Tab. `--revert` runs the Asset Compiler of the project's version, the one that made the upgrade.
- `stride template <add|list|remove>` — add, list and remove the third-party template packages that `stride new` and Game Studio find. `add` takes a `.nupkg` file or a package id of the configured sources (`--package-version` for another version than the newest made for the engine), checks it as Game Studio's *Template packages* window does (a package id is downloaded to a temporary folder and checked there), prints what it is and asks before putting that file in the global packages folder; `list` shows every package the rule finds, without the identity check of `stride new`; `remove` takes every version of a package out of the global packages folder. `--yes` skips the question, and is needed when the input is not a console. Stride's own template packages are not listed and cannot be removed.
- `stride studio [<solution>]` — open the solution, by default the one in the current folder, in Game Studio for its projects' version, else the newest installed release. `--editor wpf|avalonia` picks the Game Studio when the version has both; the default is WPF on Windows, Avalonia elsewhere. Off Windows, WPF runs under Wine when `wine` is on the PATH (setting up its prefix for Stride is up to you).
- `stride launcher` — start Stride Launcher, and install it first when it is missing: `dotnet tool update -g Stride.Launcher` with the version the bootstrapper takes (`ToolRelease`).
- `stride completion <bash|pwsh|powershell>` — print the script that completes stride's commands, options and values on Tab; `--install` installs it (bash: `~/.local/share/bash-completion/completions/stride`; PowerShell: `stride-completion.ps1` next to the profile, loaded from `profile.ps1`). The script asks `stride` itself through System.CommandLine's `[suggest]` directive, so it needs no update when commands change.
- `stride self update` / `stride version` — manage and inspect the CLI itself.

`studio`, `new`, `upgrade` and `template` choose among the installed versions as `stride sdk install` does among the published ones: `--version` takes an exact version or a line (`4.5`), `--prerelease` and `--nightly` widen what the newest version or the newest of a line may be, and `--tag` takes only a studio's custom builds (`mystudio`) or the local builds of one checkout (`dev8`). `stride studio --nightly` opens the newest installed nightly or release, `stride studio --tag dev8` the build of checkout 8.

Build/pack it from source:

```bash
dotnet build build/package.proj -t:PackageCli   # -> bin/cli/Stride.Cli.<version>.nupkg
```

# Versioning

The launcher versions are in [Stride.Launcher.Version.props](Stride.Launcher/Stride.Launcher.Version.props): `StrideLauncherToolVersion` for the .NET tool, bumped for each release, and `StrideLauncherBootstrapperVersion` for the bootstrapper and StrideSetup, bumped only when the bootstrapper or its setup changes. A pre-release adds `-p:VersionSuffix=beta1`, and only launchers that opted in update to it. See [docs/launcher/packaging.md](../../docs/launcher/packaging.md#versions).

The CLI is versioned independently of the engine (SemVer in [`Stride.Cli/Stride.Cli.csproj`](Stride.Cli/Stride.Cli.csproj)) and released by [`.github/workflows/release-cli.yml`](../../.github/workflows/release-cli.yml). See [docs/build/versioning.md](../../docs/build/versioning.md#stride-cli).

# Further reading

- [Launcher contributor documentation](../../docs/launcher/README.md) — architecture, view models, services, packaging, cross-platform notes.
- [Stride documentation](https://doc.stride3d.net/) — end-user documentation.
