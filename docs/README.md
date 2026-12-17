# Stride docs in this repository

The pages in this folder are published on [doc.stride3d.net](https://doc.stride3d.net). The stride-docs build copies them from a checkout of this repository next to it.

## For game developers

These pages describe what the engine code does for users, so they're written in the same commit as the code:

| Folder | Published as | Written with |
|---|---|---|
| [upgrade/](upgrade/) | [Upgrade guide](https://doc.stride3d.net/en/upgrade/index.html) | Each upgrade step (a `### <step ID> <title>` section of the page of its version), and each breaking change that no step makes (a "Needs your review" section) |
| [diagnostics/](diagnostics/) | [Diagnostics](https://doc.stride3d.net/latest/en/diagnostics/index.html) | Each diagnostic code (one page per code) |

A change gets a section in the upgrade guide when a game developer must check or change something in their project after upgrading, not merely because the behavior changed: a fix of behavior that no game could rely on, such as a crash or a result that differed between graphics APIs, gets none, and neither does a backport, which shares the section of its original pull request.

The "Needs your review" sections of a page are grouped by area: a `### <Area>` heading, such as `### Shaders`, `### Graphics` or `### Core`, with each section as a `#### <title>` under it. A new section goes under the area that fits it, or under a new area. The release notes show the area of each section. A page whose "Needs your review" has no area, such as `4.4.md`, has its sections as `###`. Under "Needs your review", a `####` heading is a section: a section has no headings of its own.

Each section of the upgrade guide, step or "Needs your review", opens with what changed: its first sentence says it, from what to what, or what was removed, such as "Models now get correct tangents when they are built, in every format (FBX, glTF, OBJ and the others)." The release notes show that sentence alone as the summary of the section, so it must make sense on its own; why it changed, which projects it affects and what to do come after it.

Each section ends with a line that cites the pull requests that made it, such as `Changed by [#4207](https://github.com/stride3d/stride/pull/4207).` A pull request that changes what a section describes adds itself to that line. The release notes find the changes that the guide covers by these lines, in the page of the release's version and in the pages of earlier versions: a change that no section cites is reported as missing from the guide.

A change that also ships in a patch release of an earlier version, such as 4.4.4, has its section in the page of that version (`4.4.md`), which says from which patch it applies ("From 4.4.4, ..."), and cites the pull request of `master`, not the backport. A step section can only be in the page of the version its ID names. The page of the next version can repeat a "Needs your review" section for games that come from an earlier patch.

The upgrade guide isn't versioned: it's published from `master`. The diagnostics are versioned: each version of the documentation takes them from the branch of that version (`master-4.4`, ...), like the API reference.

Their paths and relative links are the site's (`en/upgrade/...`), so their links to the manual (`../manual/...`) only work on the site. Every `.md` file in `upgrade/` and `diagnostics/` becomes a page, except in an `includes/` folder, such as [upgrade/includes/](upgrade/includes/): its files are included in pages (`[!INCLUDE [...](includes/....md)]`), and their links are relative to the file itself. Put notes for contributors in the folders below.

## For contributors

The other folders explain how Stride works and how to build and change it. They're published under [Engine architecture](https://doc.stride3d.net/en/contributors/engine/architecture/index.html).

- [build/](build/): building Stride, its build SDK, versions and packages, plugins and NativeAOT
- [asset-system/](asset-system/), [editor/](editor/), [quantum/](quantum/): assets, Game Studio and its property grid
- [launcher/](launcher/): the Stride Launcher
- [debugging/](debugging/): logging, crash reports and native crashes
