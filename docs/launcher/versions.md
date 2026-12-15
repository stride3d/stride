# Stride Versions

Managing Stride versions is the launcher's core responsibility. This file describes how versions are discovered, how install/update/uninstall flows are wired, and where to hook new behavior.

## Version kinds

```mermaid
flowchart TD
    SVM["StrideVersionViewModel<br/>(abstract)"]
    SSV["StrideStoreVersionViewModel<br/>Major.Minor from NuGet feed"]
    SSA["StrideStoreAlternateVersionViewModel<br/>Alternate patch version under the same Major.Minor"]
    SDV["StrideDevVersionViewModel<br/>Local build or DevRedirect package"]

    SVM --> SSV
    SVM --> SDV
    SSV --> SSA
```

### Rows

Each entry in `MainViewModel.StrideVersions` is a row of the version list. A `Major.Minor` has:

- one row for its releases and prereleases;
- one row for its nightly builds (`IsNightly`, "Stride 4.5 Nightly");
- one row for each tag of custom builds.

The rows are keyed by `(Major, Minor, Channel)`. `StrideVersionViewModel.ChannelOf` gives the channel: empty for the releases and prereleases, `nightly`, or the tag.

Within a `Major.Minor`, the rows come in this order (`StrideVersionViewModel.Compare`):

1. the tag rows, by tag;
2. the nightly row, as its builds are newer;
3. the release row.

A checkout of the engine has one row of its own (see [Version discovery](#version-discovery)).

A `StrideStoreVersionViewModel` holds both the latest `NugetLocalPackage` installed and the latest `NugetServerPackage` from the feed. That's how the UI knows whether a version is installed, outdated, or download-only.

### Nightly builds

Nightly builds (`PackageVersion.IsNightly`, `X.Y.Z-nightly.YYYYMMDD.N`, see [versioning.md](../build/versioning.md#nightly-builds)) are kept in their own row. So a release row's default build, "Install latest", the first install and the default active version never move to a nightly.

- A recent project on a nightly opens with the nightly row. One on a release or prerelease opens with the release row.
- The "open with" builds of a recent project list the nightlies, but the upgrade arrow only suggests them to a project already on a nightly.

The rows come from the nightly feed. "Show nightly builds" in the launcher settings:

- adds the feed to the user's NuGet.config, or removes it (`NugetStore.SetPackageSource`), then refreshes the list (`MainViewModel.ShowNightlyBuilds`);
- asks first when it is turned on (unsigned builds, project upgrades not fully tested);
- keeps the installed nightlies listed when it's off.

### Prereleases

A prerelease (`PackageVersion.IsPrerelease`) has a label starting with alpha, beta, preview or rc, as `4.5.0-beta06`, `4.5.3-beta` or `4.5.0-rc.1`. Prereleases are in the release row, with a BETA badge.

The row offers the newest release (`StrideStoreVersionViewModel.ChooseOfferedVersion`):

- A release is never offered a newer beta as an update.
- Someone on a beta is offered the newest build, beta or not.
- A line with only betas offers its newest.
- Otherwise, a beta is reached by picking it in the alternate-versions popup.

As in the CLI, a release is a version without a label (`StrideVersionViewModel.IsReleaseVersion`). A local build packed to the dev feed (`4.5.4-dev4`, with `StrideDevPackages=false`) lands in the release row, but is never offered as a release.

### Custom builds

Any other label is a custom build, such as a studio's own build of the engine.

- **Tag.** The tag of a custom build (`PackageVersion.CustomTag`) is the word its label starts with, lowercase, without the number after it: `mystudio` for `4.5.3-mystudio.32` and `4.5.3-mystudio32`.
- **Fork label.** A fork's label is `<tag>.<counter>[.<stage>]` (see [Maintaining a fork](../build/versioning.md#maintaining-a-fork)). The stage gives the kind of build:
  - alpha, beta, preview or rc: a prerelease of the tag, with the BETA badge (`4.5.11-mystudio.7.beta`);
  - `nightly.YYYYMMDD.N`: a nightly of the tag (`4.5.11-mystudio.7.nightly.20261114.3`);
  - any other stage (`rtm`), or none: a release of the tag.
- **Rows.** Each tag has a row of its own in each `Major.Minor`, and its nightlies a second one (`StrideVersionViewModel.ChannelOf`, `mystudio.nightly`). The badge of the row is the tag, cut after 12 characters.
- **No other row.** The builds of a tag are never offered in another row.
- **Numbered like a nightly.** A custom build numbered like a nightly (`4.5.3-mystudio.20261114.3`) shows its date on Start and Install, without the NIGHTLY badge.

### Version rules of the CLI

The CLI follows the same rules as the launcher.

- `stride sdk install`, `update` and `available` take a custom build only by its version or with `--tag mystudio`, never with `--prerelease` alone.
- With `--tag`, the prereleases and nightlies of the tag need `--prerelease` and `--nightly`, as Stride's do.
- `update` keeps a line on custom builds on their tag. It follows the betas of the tag as the last two rules describe.
- `--prerelease` takes only alpha, beta, preview and rc versions (`PackageVersion.IsPrerelease`), never a local build.
- A local build (`IsLocalBuild`, `-devN`) is only taken by its version, or by the tag of its checkout: `--tag dev8` (`PackageVersion.LocalBuildTag`, `VersionRules.IsEligible`).
- `stride sdk available --local-builds` also lists the local builds of every checkout (`VersionRules.IsListed`), for the Update Stride dialog of the Visual Studio extension.
- The commands that use an installed version (`stride studio`, `asset`, `new`, `upgrade`) read `--version` and these options as `install` does, among the installed versions (`VersionRules.Resolve`, `CliVersion.Options`). For example, `stride studio --version 4.5 --nightly` opens the newest installed 4.5, nightlies included.
- As in the launcher, a line with no release yet takes its newest prerelease without `--prerelease` (`VersionRules.ChooseNewest`). `stride sdk install 4.5` installs the newest 4.5 beta until 4.5.0 is out, and `update` follows the betas of that line until then.
- Like a row with a beta installed, `update` also follows the betas of a line whose newest installed release or prerelease is a beta, until its next release (`VersionRules.FollowsPrereleases`). An example is `4.5.1-beta01` after `4.5.0`, installed with `--prerelease` or by its version.

### What's new

A nightly row has no release notes. Its notes button is "What's new" (`StrideStoreVersionViewModel.WhatsNewCommand`), a GitHub compare page to the newest nightly.

The compare page starts from the first of these builds that applies (`ChooseWhatsNewRange`):

1. the newest installed nightly, when it is older;
2. the newest release or prerelease before it, of any line, never a local build: 4.4.0 for the 4.5.0 nightlies until the first 4.5 prerelease;
3. the previous nightly.

The commits come from the nuspec of the packages (`<repository commit>`, `NugetStore.GetRepositoryCommitAsync`):

- an installed package gives its own nuspec;
- otherwise, the nuspec is downloaded once from the package base address of its feed.

The tooltip names both builds. It is refreshed after each listing.

### Refresh

The icon before "Switch/update version" lists the versions again (`MainViewModel.RefreshCommand`), installed and on the feeds, so that a version published since the start shows without a restart. It skips the rest of the start: no launcher update check, news, first install, or cleanup of unused packages.

## Version discovery

`MainViewModel.FetchOnlineData` orchestrates three phases:

1. **Local.** `RetrieveLocalStrideVersions` calls `NugetStore.GetPackagesInstalled(MainPackageIds)` and filters with `FilterStrideMainPackages()` ([PackageFilterExtensions.cs](../../sources/launcher/Stride.Launcher/PackageFilterExtensions.cs)). Packages are grouped by `{Major}.{Minor}` and channel.
2. **Server.** `RetrieveServerStrideVersions` calls `NugetStore.FindSourcePackages(MainPackageIds, …)`. If the call returns nothing, `IsOffline` flips on and the UI shows an error with the accumulated log.
3. **Dev.** Dev-redirect packages (detected via `NugetStore.IsDevRedirectPackage`) are added as `StrideDevVersionViewModel`, with their real on-disk path from `NugetStore.GetRealPath`.
   - There is one row per checkout (its `-devN` suffix), in checkout order, with its WPF and Avalonia Game Studios.
   - A checkout builds one version at a time, and the stubs of its older versions only point to its project. So its row shows the version it builds (`StrideDevVersionViewModel.ChooseCheckoutVersion`). The other stubs are hidden, and removed with the row.
   - Every entry in `LauncherSettings.DeveloperVersions` is also added up front.

The same `(Major, Minor, Channel)` key is looked up with `SortedObservableCollection.BinarySearch` to merge local and server state into a single view model. The server listing only adds and updates rows. So turning the nightlies off first removes the nightly rows that aren't installed.

## NuGet store

[Stride.Core.Packages.NugetStore](../../sources/assets/Stride.Core.Packages/NugetStore.cs) is a thin facade over NuGet's v3 APIs. The launcher does not call NuGet directly — every operation goes through `NugetStore`:

| Method | Used by |
|---|---|
| `GetPackagesInstalled(ids)` | `RetrieveLocalStrideVersions` |
| `FindSourcePackages(ids, ct)` | `RetrieveServerStrideVersions`, `VsixVersionViewModel.UpdateFromStore` |
| `InstallPackage(id, version, frameworks, progress)` | `PackageVersionViewModel` download flow |
| `UninstallPackage(package, progress)` | `PackageVersionViewModel` delete flow, `MainViewModel.RemoveUnusedPackages`, `Launcher.UninstallAsync` |
| `GetUpdates(identity, …)` | `SelfUpdater` |

Every call is serialized through `MainViewModel.RunLockTask`, which takes `objectLock` and runs on a background thread.

Progress is reported via `IPackagesLogger` — `MainViewModel` implements it and stores every log line in-memory so the crash report and the "offline" dialog can attach it.

## Install / update flow

1. User clicks **Install** or **Update** on a `StrideVersionViewModel`.
2. `PackageVersionViewModel.Download(true)` runs: it sets `IsProcessing`, calls `NugetStore.InstallPackage`, and updates progress via `OnDownloadProgress`.
3. On completion, `UpdateStatus` recomputes `CanBeDownloaded` / `CanDelete` and the UI re-binds.
4. `MainViewModel.RetrieveLocalStrideVersions` is re-run to refresh the version list and to clean up any newly-unused transitive packages via `RemoveUnusedPackages` (walks `Dependencies` starting from the Stride main packages and uninstalls anything no longer referenced).
5. `UpdateAvailableEditors()` re-scans `tools/` and `lib/` for TFM subfolders containing a Game Studio executable (`Stride.GameStudio.Avalonia.Desktop.exe` on Windows, `.dll` on Linux). `SelectedEditor` is restored from `LauncherSettings.PreferredEditor` if present, otherwise the first editor found is used, and the runtime combo is refreshed for the active version.

## Uninstall flow

Two entry points:

- **Per-version**, from the UI: `PackageVersionViewModel.Delete(removeFromUi: true, confirmPrompt: true)` prompts the user, calls `NugetStore.UninstallPackage`, and updates status.
- **Launcher uninstall**, from `Stride.Launcher.exe /uninstall`, which the setup runs when the launcher is uninstalled (not on an upgrade). [Launcher.cs](../../sources/launcher/Stride.Launcher/Launcher.cs)'s `UninstallAsync`:
  1. Calls `UninstallHelper.CloseProcessesInPathsAsync` for the processes started from the launcher directory: the user closes them (OK to try again) or cancels. On Windows, it asks only about processes with a window and kills the others. On macOS and Linux, .NET gives no window handle, so it asks about every process it finds.
  2. Deletes the `.lock` files and the `.old` files of the last self-update (locked ones are skipped).
  3. Asks whether to also remove the installed Stride versions, with their size. **Keep** is the default: someone reinstalling the launcher wants them back. **Remove** uninstalls the versions and the Stride packages that only they use (`StridePackageReferences.FindRemovable`, the same walk of `Dependencies` as the cleanup after an uninstall in the UI). Local builds and what they use are never removed. The processes running from those packages (Game Studio) are checked first, through `NugetStore.UninstallGuard`. A Game Studio run by the `dotnet` muxer (on macOS and Linux, or re-executed on another .NET major) runs outside the package, so the check finds it by the marker it holds (`HostInstanceMutex`).
  4. Cancels the app's `CancellationTokenSource` so the main loop exits.

  With `/quiet`, or when the process has no desktop, nothing is shown, not even an app: a dialog there would be invisible, or would block the setup.

  - The setup passes `/quiet` when the MSI shows no dialog: `msiexec /x … /qn`, or `/qr` as in `winget uninstall`.
  - The process has no desktop when `Environment.UserInteractive` is false: SYSTEM or session 0, e.g. Intune.

  In that mode:

  - Step 1 asks nobody: `UninstallHelper.EndProcessesInPaths` asks each running launcher to close its window, and kills it after 5 seconds. A running launcher keeps the tool's files in use, and the `dotnet tool uninstall` that follows would fail.
  - Step 2 runs as usual.
  - Step 3 keeps the versions. Removing the versions in a script belongs to the CLI (`stride sdk uninstall <version>`).

`UninstallHelper` also sets `NugetStore.UninstallGuard`, so that the store closes lingering processes before it removes packages: this is why it lives as a disposable member on `MainViewModel` (`uninstallHelper`).

The CLI's `stride sdk uninstall <version>`, and `stride sdk update` when it retires the previous version of a line, run the same check before they delete anything (`PackageProcesses`, shared with the launcher: the processes in the package folders, then the Game Studio marker). They don't ask and close nothing: they list what runs and refuse, as a script has no one to answer. `update` keeps that version, no longer managed, and still moves the line to the new one.

## Editor discovery

`StrideVersionViewModel.AvailableEditors` is an `ObservableList<string>` populated by scanning every framework folder of the package install paths (`PackageProcesses.FrameworkDirectories`; a dev-redirect version scans `bin/<Configuration>/` of the in-tree project instead). The launcher looks for:

```
{InstallPath}/tools/{framework}/Stride.GameStudio.Avalonia.Desktop.{exe|dll}
{InstallPath}/lib/{framework}/Stride.GameStudio.Avalonia.Desktop.{exe|dll}
```

On Windows, `Stride.GameStudio.exe` is also considered. The first folder holding an editor wins; each editor's folder is remembered for `LocateMainExecutable`. Stride 4.0 shipped both a `net472` and a `net5.0-windows` editor, which is why the legacy `lib/net472/Stride.GameStudio.exe` fallback still exists; since 4.1 every version ships one framework folder per editor.

## Runtime choice

`MainViewModel.AvailableRuntimes` lists the .NET runtimes the editor can start on:

- ".NET N or newer (default)", where N is the major of the runtimeconfig of the active version's editor;
- ".NET M or newer", for each .NET major M above it.

Only the majors with both a runtime and an SDK installed are listed (`DotNetInstall.Detect`).

- A choice is a minimum: a project that needs a newer major still gets it.
- A `global.json` SDK pin wins over the choice.
- The list is only shown when the editor takes the choice (`DotNetHostSelector.SupportsHostSelection`, a type-reference scan of the editor assembly). So older editors never receive `--framework`.
- An explicit choice starts the editor through `dotnet exec --runtimeconfig <generated>`.
- The default entry passes no choice. It starts the apphost, and the editor re-executes itself when the project or a `global.json` SDK pin needs a newer major, or when no SDK of its own major is installed. A newer SDK that is only the newest installed does not move it: the editor loads the SDK of its own major.

## VSIX

`VsixVersionViewModel` treats the Visual Studio extension as a NuGet package, `Stride.VisualStudio.Package`: installing it runs the package's `tools\packageinstall.exe`, which runs `VSIXInstaller.exe`. `MainViewModel` has one per Visual Studio, each taking the package versions `NugetStore.VsixPackageVersions` gives it:

- `VsixPackage2026` (`VS2026`, packages 4.4 and later): the out-of-process extension, for Visual Studio 18.11 and later (`VisualStudioVersions.StrideExtensionMinimumVersion`). Its button always shows; without such a Visual Studio it is disabled, and the tile links to the Visual Studio download page. It is the only extension offered after the first install of Stride.
- `VsixPackage2022` (`VS2022`, packages 4.1 to 4.3.x): the legacy in-process extension, for Stride 4.3 and older. Its button has a LEGACY badge, and shows only when Visual Studio 2022 is installed.

A pre-release belongs to the line of its version: 4.4.0-beta1 is a package for Visual Studio 2026 (`VsixVersionViewModel.IsFor`).

An update first runs the installed package's own `packageinstall /uninstall`, then installs the new one. That is why each Visual Studio has a row of its own, which never offers a package its Visual Studio can't take.

The `packageinstall` of 4.4 and later:

- names the Visual Studio 18.11+ instances in each `VSIXInstaller` call (`/instanceIds:`), so that it removes the legacy extension from them only and leaves Visual Studio 2022 as it is;
- refuses to install when there is no such instance.

## Adding a new version kind

1. Create a subclass of `StrideVersionViewModel` (or `StrideStoreVersionViewModel` for "looks like a store version but from a different source").
2. Override `UpdateStatus` to describe when the entry is downloadable vs installed.
3. Populate it from `MainViewModel` — either from a settings source (like `LauncherSettings.DeveloperVersions`) or from a new NuGet query.
4. If the UI needs to distinguish it, add a DataTemplate in `MainView.axaml` keyed on the concrete type.
