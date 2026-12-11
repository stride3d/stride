# Stride docs in this repository

The pages in this folder are published on [doc.stride3d.net](https://doc.stride3d.net). The stride-docs build copies them from a checkout of this repository next to it.

## For game developers

These pages describe what the engine code does for users, so they're written in the same commit as the code:

| Folder | Published as | Written with |
|---|---|---|
| [diagnostics/](diagnostics/) | [Diagnostics](https://doc.stride3d.net/latest/en/diagnostics/index.html) | Each diagnostic code (one page per code) |

The diagnostics are versioned: each version of the documentation takes them from the branch of that version (`master-4.4`, ...), like the API reference, so this branch has the pages of the codes that 4.4 reports. The upgrade guide isn't versioned: it's published from `docs/upgrade/` of `master`, which has the page of every version, so an upgrade step or a breaking change of a 4.4 patch gets its section there.

Their paths and relative links are the site's (`en/diagnostics/...`), so their links to the manual (`../manual/...`) only work on the site. Every `.md` file in `diagnostics/` becomes a page. Put notes for contributors in the folders below.

## For contributors

The other folders explain how Stride works and how to build and change it. They're published under [Engine architecture](https://doc.stride3d.net/en/contributors/engine/architecture/index.html).

- [build/](build/): building Stride, its build SDK, versions and packages, plugins and NativeAOT
- [asset-system/](asset-system/), [editor/](editor/), [quantum/](quantum/): assets, Game Studio and its property grid
- [launcher/](launcher/): the Stride Launcher
- [debugging/](debugging/): logging, crash reports and native crashes
