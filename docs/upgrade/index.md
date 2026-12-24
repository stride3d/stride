# Upgrade guide

When you open a project made with an older version of Stride, Game Studio (or `stride upgrade`) upgrades it in steps. Each step has an ID, such as `Stride-4.5.0-P2`:

- `Stride` is the upgrader: Stride itself, or a plugin.
- `4.5.0` is the version where the change happened. The step runs for a project upgraded from an older version.
- The letter is the kind of step: `C` changes your C# code, `P` changes your project file and the files next to it.
- The number is the order of the step among the steps of that kind and version.

The log and `upgrade-report.md` link each step to its section below. A section says what the step does, and how to do it by hand when the step failed or didn't run.

## What happens when a step fails

- A step that can't change one file leaves that file as it was and changes the others. The upgrade goes on, and `upgrade-report.md`, next to the solution, lists the files to fix by hand.
- A step of the whole project (the project file, the package references, or the code as a whole) stops the upgrade of the whole solution, so that its projects stay on one version. Game Studio then asks what to do with the files:
  - **Revert** (the default) puts back every file the upgrade changed, in every project. The projects stay on their version, and their next upgrade runs every step again. The report of the upgrade goes in the backup folder (`.stride-backup-<date>`, next to the solution), with the files it explains.
  - **Keep** leaves the files as the upgrade left them, and opens the solution. Each project that didn't finish records the steps that are left (`Unfinished` in its `StrideUpgradeRecord`), also a project that only stopped because a project it references failed.
- An upgrade that left items to do by hand, kept or finished, keeps its backup, and the records of its projects name it (`Backup` in their `StrideUpgradeRecord`). You can then [revert it](#revert-an-upgrade) later.
- Without a backup, there is nothing to put back: the files are always kept.
- `stride upgrade` reverts by default. Pass `--keep-partial` to keep the files, and `--report <file>` to write what the upgrade did to a file.

![Game Studio asks to revert or keep the files of a failed upgrade](media/upgrade-failed.webp)

## Code steps and the packages of your version

Code steps read your code with the Stride packages it was written for, the version your project names: the API they change is only in those. Before they run, the upgrade looks in your C# files for the names each code step changes, such as the name of a renamed member. Names in comments and strings don't count. A step whose names your code doesn't have doesn't run: `upgrade-report.md` lists it as not needed. A code step that can't name what it changes always runs, such as a custom step, or one that changes a constructor, an operator, a conversion or an indexer, whose uses don't spell its name. When no code step is needed, the upgrade doesn't need the packages of your version.

When no feed has your version, such as a local build (`4.5.4-dev14`) that only your computer had, code steps run against another published build. The builds are those of your project's NuGet sources, such as nuget.org or the nightly feed, and those in the NuGet packages of your computer (`%UserProfile%\.nuget\packages`), which has every build it restored. That also works offline: when a feed can't be read and your version isn't in these packages, the upgrade takes a build from them. A build of the same or a later number counts only when every Stride package your project references has it: your NuGet packages may have a nightly of `Stride.Engine` but not of `Stride.Audio`. The log names the build, in a warning when its number isn't the one of your version. The build is chosen in this order:

1. A build of the same number, such as a nightly of 4.5.4. Every build of a number has the API of that number.
2. Else the lowest build of a later number that is below the first code step your code needs. From that step on, the API it changes is gone.
3. Else the newest older build, such as 4.4.4 for 4.5.1. It lacks the API that came after it, so `upgrade-report.md` lists each change of the code steps as one to review, and says why above them. While the code steps run, a reference to a package that this build doesn't have is left out of the project.

```mermaid
flowchart TD
  A{Does your code use a name that a code step changes?} -->|no| N[No packages of your version needed]
  A -->|yes, or a step can't name what it changes| B{Does a feed have your version?}
  B -->|yes| V[Code steps run against your version]
  B -->|no| C{A published build of the same number?}
  C -->|yes| P[Code steps run against that build]
  C -->|no| D{A published build of a later number, below the first code step your code needs?}
  D -->|yes| P
  D -->|no| E{An older published build?}
  E -->|yes| R[Code steps run against it, and each change is to review]
  E -->|no| Q{{You choose: upgrade without migrating code?}}
  Q -->|Stop, the default| S[The upgrade stops before changing anything]
  Q -->|Upgrade without migrating code| W[Project steps run, code steps are listed as not run]
  classDef choice stroke-width:3px,stroke-dasharray:6 3
  class Q choice
```

A local build of another checkout is never taken. A fork's build (`4.5.10-mystudio.7`) takes the fork's builds first, older ones included, and Stride's own only when the fork has none: the fork's number is the one of the Stride branch it merged.

An older build, or Stride's own build for a fork, lacks some API that your code uses, so that code doesn't compile against it. A code step can't tell whether such code is what it changes. `upgrade-report.md` lists these places under **Needs your review**: each place with a name the step changes that the step left as it was, and whose code doesn't compile against that build. Check them by hand.

A package that neither a feed nor the NuGet packages of your computer has, such as a library of your game when you are offline, doesn't stop the code steps: they run without it. A package of Stride, or of the plugin whose code steps run, or a package they depend on, is needed: without it, those code steps can't run. Code that uses a package they ran without doesn't compile there either, so `upgrade-report.md` lists those places under **Needs your review** too, and names the packages.

The upgrade still starts from your version. Its project steps, its record and `upgrade-report.md` use that version, and the report names the build the code steps ran against.

When a code step is needed but can't run, as the project isn't restored or no build fits, Game Studio asks first:

- **Stop**, the default: the upgrade of the project stops before it changes anything, and says why. `upgrade-report.md` starts with a section **Stopped: nothing was changed**, with the reason and what to do, then lists the steps that the next upgrade runs. Nothing there is to do by hand: fix the reason, then upgrade again.
- **Upgrade without migrating code**: the project steps run, and the project moves to the new version. `upgrade-report.md` lists the code steps under **Not run**, with why, and with each place of your code that has a name a step changes. Fix that code by hand: the build errors point to most of it.

`stride upgrade` stops unless you pass `--without-code-steps`. A tool that runs the upgrade, such as the Visual Studio extension, asks the question with `--ask-without-code-steps`.

## Finish an unfinished upgrade

A project with an unfinished upgrade opens as it is. While the upgrade is unfinished, Game Studio shows a banner:

![The banner of an unfinished upgrade](media/upgrade-unfinished-banner.webp)

- **Open the report** opens the `upgrade-report.md` of the solution, which lists the steps that are left.
- **Retry** runs the project steps that are left again. The upgrade is finished once none is left. Code steps don't run again, as they read the API of the old version: do them by hand, as `upgrade-report.md` lists them, then mark the upgrade as finished. The banner shows **Retry** only while a step that is left can run again.
- **Revert** puts back the files as they were before the upgrade (see [Revert an upgrade](#revert-an-upgrade)).
- **Mark as finished** records that you did the steps that are left by hand.

No new upgrade runs on a project until its last upgrade is finished. When a newer version of Stride has steps for it, Game Studio asks first, for the whole solution: **Retry**, **Revert**, **Mark as finished**, or **Not now**, which opens the project as it is, without the new upgrade.

![Game Studio asks about an unfinished upgrade before a new one](media/upgrade-unfinished-question.webp)

From the command line:

- `stride upgrade --retry` runs the steps that are left again, and upgrades the project once none is left.
- `stride upgrade --mark-finished` marks the upgrade as finished, and upgrades the project.

On the version the project already has, both only finish the upgrade.

## Revert an upgrade

An upgrade that left items to do by hand can be reverted while its backup folder is there: an upgrade that stopped and whose files were kept, or one that finished with files to fix by hand. In Game Studio, **Revert** is on the banner, and in the question before a new upgrade.

The revert puts back every file the upgrade changed, in every project, as it was before the upgrade. It first copies the files as they are now to a `reverted-<date>` folder of the backup, so nothing is lost. Before it starts, Game Studio lists the files that changed since the upgrade: after the revert, their changes are only in that folder. Changes not saved in Game Studio are lost. Game Studio then opens the project again, and upgrades it again.

From the command line, `stride upgrade --revert` puts the files back and doesn't upgrade again. It takes no version, and no other option but `--verbose`.

When some files can't be put back, the log names their backup folder: copy them from there by hand, then open the project again.

## The upgrade report

`upgrade-report.md` is next to the solution, or next to the project when no solution lists it. It has a section for each upgrade, revert, and upgrade marked as finished, with the newest section on top. An upgrade with nothing left to do by hand doesn't create the file, but adds its section to a file that is already there.

Delete `upgrade-report.md` once you handled its items. Once the upgrade is finished, Game Studio shows a banner while the solution has the file or the backup of its last upgrade, with **Remove the report**, **Remove the backup**, or **Remove the report and backup**. Once its backup is removed, an upgrade can no longer be reverted. Backup folders are usually not in version control: on another computer, the banner doesn't offer **Revert**.

![The banner of an upgrade report](media/upgrade-report-banner.webp)

## Versions

- [Stride 4.6](4.6.md)
- [Stride 4.5](4.5.md)
- [Stride 4.4](4.4.md)
- [Stride 4.3](4.3.md)
- [Stride 4.2](4.2.md)
- [Stride 4.1](4.1.md)
