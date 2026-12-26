# Stride `dotnet new` Templates

Four NuGet packages ship Stride templates for the `dotnet new` engine:

| Package | Contents | Distribution |
|---|---|---|
| **`Stride.Templates.Games`** | `stride-game` (blank NewGame starter) | Bundled with GameStudio installer |
| **`Stride.Templates.Games.Starters`** | `stride-fps`, `stride-platformer2d`, `stride-topdownrpg`, `stride-thirdpersonplatformer`, `stride-vrsandbox` | nuget.org (CLI install / future template store) |
| **`Stride.Templates.Samples`** | 18 feature demos (tutorials, games, graphics, physics, UI, particles, input, audio) | nuget.org (CLI install / future template store) |
| **`Stride.Templates.AssetPacks`** | 4 asset packs as item templates: `stride-pack-buildingblocks`, `stride-pack-animatedmodels`, `stride-pack-materials`, `stride-pack-particles` | nuget.org (downloaded on demand by GameStudio's New Game dialog / the `stride` CLI) |

GameStudio's "New Project" dialog and CLI `dotnet new` consume the same packages — there is one template flow, not two.

## End-user usage (CLI)

```bash
dotnet new install Stride.Templates.Games
dotnet new stride-game -n MyGame
cd MyGame
dotnet run --project MyGame.Windows
```

Genre starters and feature demos require their own package install:

```bash
# Opinionated game-genre starter (FPS, Platformer2D, TopDownRPG, third-person, VR)
dotnet new install Stride.Templates.Games.Starters
dotnet new stride-fps -n MyShooter
cd MyShooter && dotnet run --project MyShooter.Windows

# Feature demos / tutorials (18 templates: stride-csharp-beginner / -intermediate,
# stride-jumpyjet, stride-spaceescape, stride-animatedmodel, stride-particles,
# stride-bepuphysics, stride-physics, stride-ui-menu, ...)
dotnet new install Stride.Templates.Samples
dotnet new stride-jumpyjet -n MyJumpyJet
cd MyJumpyJet && dotnet run --project MyJumpyJet.Windows
```

Asset packs are *item* templates: they drop ready-made assets into an existing game library
(the same content the New Game dialog offers as checkboxes):

```bash
dotnet new install Stride.Templates.AssetPacks
cd MyGame/MyGame.Game
dotnet new stride-pack-buildingblocks   # merges the pack's Assets/ + Resources/ into the current folder
```

`dotnet new` writes to the current folder whatever the project lists in its `AssetFolders`. A project
with other folders (the samples list `../Assets/Shared`) does not see the pack then.

The `stride` CLI needs neither install: it resolves the template packages and downloads the asset
packs the first time they are needed. `stride new stride-pack-buildingblocks` also finds where the pack
has to go, from the solution folder or from a package folder:

- **The package:** the one around the current folder, else the game library. From a platform project,
  the library next to it. If it can't choose, it gives an error and writes nothing.
- **The folders:** the pack's `Assets/*` goes into the first folder of the package's `AssetFolders`, and
  its `Resources/*` into the first folder of its `ResourceFolders`. The assets keep their URLs. The
  `.sdpkg` is not edited, and no folder is added to it: a pack with resources gives an error and writes
  nothing if the package lists no resource folder.
- **The paths:** if the relative path between the two folders is not `../Resources`, the paths in the
  pack's assets that lead to one of its resources are rewritten: the values tagged `!file` and the keys of
  `~SourceHashes`. Nothing else in a file changes. A folder that no relative path reaches gives an error
  and writes nothing.
- **The files already there:** a pack that would replace files of the package, as when it is added a
  second time, gives an error that lists them and writes nothing. `--force` replaces them, as with
  `dotnet new`.

The paths of a pack's assets need the `!file` tag. `stride upgrade --resave-all` adds it to the assets
saved without it.

`-o <folder>` skips this: `<folder>/Assets` and `<folder>/Resources` are written, with a warning if no
package sees them.

The pack comes from the version of that project (or from `--version`), and the project stays on its
version.

`dotnet new -l` after the installs lists every available stride-* short name.

Common parameters (template-dependent):

| Parameter | Values | Meaning |
|---|---|---|
| `-n` / `--name` | string | Project name; substitutes `MyTemplate` literal throughout |
| `--platforms` | `host` / `windows` / `linux` / `macos` / `ios` / `android` (pipe-joined for multiple) | Per-platform exec projects to include. `host` auto-detects current OS. |
| `--HDR` | `true` / `false` | HDR rendering pipeline (requires `graphicsProfile >= 10.0`) |
| `--graphicsProfile` | `9.0` / `10.0` / `11.0` | Shader feature level |
| `--orientation` | `Default` / `LandscapeLeft` / `LandscapeRight` / `Portrait` | Mobile display orientation |

`dotnet new <template> --help` lists the parameters each template accepts.

## Third-party template packages

Game Studio and the `stride` CLI also offer the templates of packages that are not Stride's. A package is
found when it is in NuGet's global packages folder or in a local-folder package source, and:

- declares the NuGet package type `Template` and has the tag `stride-template`;
- names the engine version it is made for with a dependency on `Stride.Core` (the marker). Of the versions
  of one package, the newest whose marker is not above the engine is taken, else the newest without a marker.
  A package whose versions are all made for a newer engine is left out.

Stride's own packages (the four above) are never found this way: the engine names their versions. Stride's
packages take their template identities first, then the other packages in id order, and a package with a
template whose identity an earlier one already serves is left out, whatever was installed before (Stride's
content downloaded later takes its identities back). Every `template.json` of a package counts, wherever it is
in the package, since the template engine loads them all. Game Studio's *Template packages* window and the line
`stride new` prints on stderr name the package that holds the identity. `stride template list` lists every package the
rule finds, without this check.

A game template is offered on the start screen by the rule of Stride's own (the `Offer` key above): a
`!TemplateSample`, or a `.sdtpl` whose `Offer` names `NewSolution`; without a `.sdtpl`, a `template.json`
whose `type` tag is `solution`, which the generator writes for a sample (a `project` one is not offered
there). It shows in the group its `.sdtpl` or its `template.json` names, else in
*Other*, with a last line in its description: "From &lt;id&gt; &lt;version&gt; by &lt;authors&gt;.". An asset
pack (an item template) shows in the New Game window under the id of its package, after Stride's packs.
`stride new list` lists the templates of each package under its id.

In an open project, *Add asset pack...* of the cross-platform Game Studio (Project menu, or the context menu
of a package) offers the same packs. The ones from the template packages that the project's plugins name come
first (see [Templates in a package of their own](../../docs/build/plugins.md#templates-in-a-package-of-their-own)),
at the versions they name, even when a newer one is installed. These versions stay in use, on the start screen
too, until *Add asset pack* opens for another project or Game Studio closes. A pack that would replace files
of the project is refused, with the files named. Adding a pack cannot be undone.

To add or remove a package:

- **Game Studio** (the cross-platform one; the WPF Game Studio shows the packages' templates but has no
  window to manage them): *Template packages* on the start screen lists the packages found, with their
  version, authors, licence, the engine version they are made for ("Engine version unknown" without a
  marker) and contents. *Add from a file...* takes a `.nupkg`, under any file name; *Add by package id*
  takes an id of the configured sources, whose `.nupkg` is downloaded to a temporary folder first. Its
  *Version* list shows the versions the sources have, each with the engine version it is made for; the
  ones that would be refused are disabled, and the version taken when none is chosen is selected: the
  newest whose marker is not above the engine, else the newest without a marker. The file is checked (type, tag, marker, not one of Stride's), Game Studio asks with what it is and
  where it comes from, and only then puts that file, as it is, in the global packages folder (nothing of
  it runs, and its dependencies are not restored), and shows its templates without a restart. *Remove*
  takes every version of it out of the global packages folder.
- **CLI**: `stride template add <file or id> [--package-version <v>] [--yes]`, `stride template list`,
  `stride template remove <id> [--yes]`, with the same checks and texts (see the
  [launcher README](../launcher/README.md#cli-stride)).

A package found in a local-folder source is not removed by either: its file is in a folder Stride does not
change, so the window and the CLI say to take it out of that folder.

Templates contain project files and code that run when a project made from them is built: add only packages
you trust.

To make such a package, see [Making a template package](#making-a-template-package).

## Making a template package

A project that references the `Stride.Templates.Build` package makes a template package with `dotnet pack`, from
samples kept anywhere. The package brings the template generator and the targets the four packages above use,
and gives the package the type, the tag and the checks of
[Third-party template packages](#third-party-template-packages):

```xml
<Project Sdk="Microsoft.Build.NoTargets/3.7.134">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <PackageId>ColorRise.Tessera.Templates</PackageId>
    <Authors>Color-Rise</Authors>
    <Description>A top-down town game and two packs of tiles for Tessera.</Description>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Stride.Templates.Build" Version="$(TesseraStrideVersion)" PrivateAssets="all" />
    <!-- The engine version these templates are made for: Game Studio and the stride CLI read it -->
    <PackageReference Include="Stride.Core" Version="$(TesseraStrideVersion)" IncludeAssets="contentfiles" />
  </ItemGroup>
  <ItemGroup>
    <StrideSampleTemplate Include="tessera-topdown" SamplePath="..\..\sample\Thornwick" ExcludeFolders="Thornwick.Tests;tools" />
    <StrideSampleTemplate Include="tessera-pack-town" SamplePath="packs\TinyTown" />
    <StrideTemplatePackageProject Include="..\..\src\ColorRise.Tessera\ColorRise.Tessera.csproj" />
  </ItemGroup>
</Project>
```

`dotnet pack` gives the package; `dotnet pack -p:StrideVerifyTemplates=true` also builds a game made from each
game template.

The reference to `Stride.Core` is the marker: Game Studio and the CLI read the engine version of the templates
from the package's dependencies. A package cannot add a reference to the project that uses it, so the project
writes this line, and the build stops if it is missing, names another version than `Stride.Templates.Build`, or
is left out of the package's dependencies (`IncludeAssets="none"`, `PrivateAssets="all"`).
`IncludeAssets="contentfiles"` keeps it in the package's dependencies without using anything of `Stride.Core`.
With central package management, the version comes from `VersionOverride` or the `PackageVersion` item, and it
is compared as written: give a number, not a range.

| Item or property | What it does |
|---|---|
| `StrideSampleTemplate` | One template. `Include` is its short name, `SamplePath` its sample folder. |
| `ExcludeFolders` (metadata of `StrideSampleTemplate`) | Folders of the sample to leave out (tests, tools), relative to it, separated by `;`. Each must exist in the sample; a project of the template that references one of them stops the build. |
| `StrideTemplatePackageProject` | A project outside the samples that ships as a package. A sample's reference to it becomes a `PackageReference` to its package, at the id and version the project packs, read from the project, or given by both `PackageId` and `Version` metadata (then the project is not read; one of the two alone stops the build). The reference keeps its `Condition` and its `PrivateAssets`, `IncludeAssets` and `ExcludeAssets`. A reference to any other project outside the sample that is not an asset pack stops the build. |
| `StrideTemplateAuthor`, `StrideTemplateIdentityPrefix` | The `author` written in each template (default: `Authors`, which the .NET SDK sets to the project's name when the project has none) and the start of its identity, `<prefix>.<short name>` (default: `PackageId`). |
| `StrideTemplatesEngineVersion` | The Stride version stamped into the templates, which the marker must name (default: the version of `Stride.Templates.Build`). |
| `StrideTemplateMarkerCheck` | `false`: the marker is not checked. |
| `StrideTemplatesSkipPrune` | `true`: keep the assets of a game that no scene or root asset uses (faster, larger package). |
| `StrideTemplateContentRoot` | Where the templates are made before the pack (default: `obj/template-content`). Emptied at each pack. |
| `StrideVerifyTemplates` | `true`: after the templates are made, install them in a private `dotnet new` registry, create a game from each game template in a folder where no `Directory.Build.*` file applies, and build it: its game library and other projects, then the project of the platform of the machine (`.Windows`, `.Linux` or `.macOS`), whose build compiles the assets. The other platforms are not built: they need their workloads. Asset packs are not checked this way. |
| `StrideVerifyTemplatesPath` | Where those games are made, one folder per template (default: `obj/template-verify/`). A game that does not build is left there. A folder of that name with files the check did not make stops it. |
| `StrideVerifyTemplatesBuildArguments` | Arguments of those builds, separated by `;`, such as `--source` with a folder of packages that are not on nuget.org yet. On Windows, a trailing `\` is kept. |

What a sample must be:

- **A game**: a folder with one game, its library and its platform projects (a platform the sample has no
  project for gets the one of Stride's *New Game*), and a `!TemplateSample` `.sdtpl`. Its projects state their own
  target framework and settings: nothing may come from a `Directory.Build.props` above the folder, because a game
  made from the template has none, except the Stride version, which a project may give as a number or as one
  property (`Version="$(TesseraStrideVersion)"`): the template gets the engine version of the package. It may
  reference asset pack projects (they are copied in) and the projects listed as
  `StrideTemplatePackageProject`. Its name is replaced with the name of the user's game everywhere, so it must not
  be a part of the id of a package it references (a sample `Fog` in a plugin `Acme.Fog`): the build stops.
- **An asset pack**: a folder with `Assets/`, `Resources/` and a `!TemplateAssetPack` `.sdtpl`, as in
  [Adding a new asset pack](#adding-a-new-asset-pack).
- Short names and identities are the author's own: a short name starts with the author's or the plugin's prefix
  (`tessera-...`), never with `stride-`. The build warns about a `stride-` short name in a package whose id does
  not start with `Stride.`.

To try the package: `stride new <short name> -p <the .nupkg>` creates a project from one of its templates without
adding it; `stride template add <the .nupkg>` or *Add from a file...* in Game Studio's *Template packages*
window adds it, and its templates show as described above.

## Developing locally

Building `Stride.Templates.Games` produces its `.nupkg` in `bin/packages/` and auto-deploys it to `%LocalAppData%\stride\nugetdev` so the GameStudio bridge picks it up on next editor launch:

```bash
dotnet build sources/templates/Stride.Templates.Games/Stride.Templates.Games.csproj
```

The three content packages (Starters, Samples, AssetPacks) are **not packed by a normal build**: GameStudio and the CLI use the published content version the engine names (see [Sample versioning](#sample-versioning)). While editing samples, opt the pack in; it is worktree-suffixed (`4.5.1-beta-dev2`) and wins over the published content on this checkout. A build with the flag off removes it again:

```bash
dotnet build sources/templates/Stride.Templates.Samples -p:StridePackContentTemplates=true   # or set StridePackContentTemplates in build/Stride.Local.props
dotnet msbuild build/samples.proj -t:CleanContentTemplates                            # remove the dev packs without a build
```

Opt in to register the freshly-built `.nupkg` with your global `dotnet new` registry on every build — handy when iterating on template content and testing via CLI:

```bash
dotnet build sources/templates/Stride.Templates.Games/Stride.Templates.Games.csproj -p:StrideInstallTemplate=true
```

For persistent opt-in across builds, drop a `Directory.Build.user.props` in your checkout root (gitignored) with:

```xml
<Project>
  <PropertyGroup>
    <StrideInstallTemplate>true</StrideInstallTemplate>
  </PropertyGroup>
</Project>
```

End-to-end smoke test (pack → `dotnet new install` → instantiate → `dotnet restore`):

```bash
dotnet test tests/enduser/Stride.Templates.Tests
```

CI release pack — produces the version-stamped, fully-preprocessed `.nupkg` (asset prune + final schema migrations) that ships to nuget.org:

```bash
dotnet pack sources/templates/Stride.Templates.Games -p:StridePackageBuild=true
```

## Sample versioning

In-repo samples are committed at the **version of their last upgrade**, which records the upgrader gates they had, but locally only the `-devN` dev packages exist — so switch them to the local dev version to build/edit (e.g. in GameStudio), and back before committing. `SamplesToDevEngine` rewrites the `Stride.*` references on the engine's number in the sample csprojs to this checkout's dev build (real edits); `SamplesToReleaseEngine` rewrites them back to the committed version. A sample on a lower number needs `UpgradeSamples`.

Each project of a template records the Stride version it is created with in `<StrideUpgradeRecord Include="Stride" Version="..." />`, as an upgrade records the version it moved the project to: the preprocessor sets it to the version of the template's Stride references, so the samples don't commit it.

`Stride.Templates.Games` is engine-versioned. `Stride.Templates.Samples` + `.Games.Starters` + `.AssetPacks` are content-versioned: `StrideSamplesVersion` ([`StrideSamplesVersion.props`](StrideSamplesVersion.props)) is the exact published content version the engine uses. Sample changes are merged like any other change; a release publishes new packs as soon as a sample is on its version (the `Upgrade Samples` workflow moves them), and commits that version. Full details (engine version, `-devN`, the samples release, the release order, the resolver) — including why — are in **[docs/build/versioning.md](../../docs/build/versioning.md)**.

```bash
dotnet msbuild build/samples.proj -t:SamplesToDevEngine                          # before editing/building (e.g. GameStudio)
dotnet msbuild build/samples.proj -t:SamplesToReleaseEngine                      # before committing
dotnet msbuild build/samples.proj -t:PrepareSamplesForRelease                    # upgrade the samples to this engine and pack them
```

## Adding a new template sample

1. **Author the sample** at `samples/<Category>/<SampleName>/<SampleName>/`. Standard Stride sample layout: `.Game/<SampleName>.Game.csproj` + `.Game/<SampleName>.Game.sdpkg`, optional `.Windows/<SampleName>.Windows.csproj` (and other per-platform exec dirs), `Assets/`, `Resources/`. The sample must `dotnet build` cleanly on its own (after `SamplesToDevEngine` — see [Sample versioning](#sample-versioning)) — the preprocessor only stages and transforms, it doesn't fix broken inputs.

2. **Drop a `.sdtpl`** at `samples/<Category>/<SampleName>/<SampleName>/<SampleName>.sdtpl`:

    ```yaml
    !TemplateSample
    Id: <new-guid>
    Name: "Sample game: MyCoolSample"
    Scope: Session
    Description: A short blurb for the dialog row.
    FullDescription: Multi-line elaboration shown in the dialog detail pane.
    Group: Samples/Games
    Icon: .sdtpl/icon.png
    DefaultOutputName: MyCoolSample
    Screenshots:
        - .sdtpl/screenshot_small.jpg
    Parameters:
        - HDR
        - graphicsProfile
        - orientation
    ```

    `Parameters` declares which optional preprocessor-emitted parameters this template opts into. `Icon` and `Screenshots` are relative to the `.sdtpl` file; paths escaping the sample dir (e.g. `../../.sdtpl/shared.png`) are auto-copied into the per-template content at pack time.

    The optional `Offer` key says which dialogs list the template. Without it, the tag decides: a `!TemplateSample` is offered for a new solution (the startup dialog), a `!Template` for an existing one (the new project window). `Offer: NewSolution, ExistingSolution` lists it in both, as `samples/Plugin/Plugin/Plugin.sdtpl` does.

3. **Wire it into a package** by adding a `<StrideSampleTemplate>` item to the appropriate `Stride.Templates.*.csproj`:

    ```xml
    <StrideSampleTemplate Include="stride-mycoolsample">
      <SamplePath>$(StrideRoot)samples/Category/MyCoolSample/MyCoolSample</SamplePath>
    </StrideSampleTemplate>
    ```

    The `Include` value is the `dotnet new` short name. Pick the package by content type: `Stride.Templates.Games.Starters` for an opinionated game-genre starter, `Stride.Templates.Samples` for a feature demo.

4. **Build the package**. The preprocessor handles GUID rewriting (sample-internal → template.json placeholders, engine archetype Ids preserved), `ProjectReference` dep-collapse (a shared pack is inlined into the folders of the package that references it, as `stride new` adds a pack: see "The paths" and "The version" above; a pack whose paths would need a rewrite and have no `!file` tag stops the build), sourceName rename (`MyCoolSample` → `MyTemplate` → user's `-n` value at instantiation), `.sln` synthesis with platform-conditional project sections, and `template.json` emission. Inspect the output at `obj/template-content/stride-mycoolsample/` before packing if you want to verify the transforms.

## Adding a new asset pack

Asset packs take a reduced pipeline: only `Assets/` + `Resources/` are staged, packed as a dotnet
new **item** template (no sourceName rename, no GUID placeholdering, no prune). Declare one with a
`!TemplateAssetPack` .sdtpl at the pack root (see `samples/Templates/Packs/PrototypingBlocks/`):

```yaml
!TemplateAssetPack
Id: <new-guid>
Name: "My pack"
Description: A short blurb shown next to the checkbox.
Group: AssetPacks
```

then add a `<StrideSampleTemplate>` entry to `Stride.Templates.AssetPacks.csproj`. GameStudio's
New Game dialog lists every item template of the AssetPacks package as a checkbox (templates whose
`.sdtpl` `Parameters` list includes `assetPacks` opt into the section; today that's `stride-game`),
and instantiates each selected pack into the generated game library.

A pack has `Assets/` and `Resources/` at its top level and nothing else: the generator and `stride new`
refuse anything other than these two folders. Its assets must find their resources through the
folder they share, as in `Source: ../../Resources/...`, and `stride new` adapts these paths to the package.

Outside this repository, a pack is made like a game template (see
[Making a template package](#making-a-template-package)). It can also be written by hand: a template
package with this file as `content/<name>/.template.config/template.json`, next to `Assets/` and
`Resources/`. Try it with `stride new <short name> -p <path to the .nupkg>`.

```json
{
  "$schema": "http://json.schemastore.org/template",
  "author": "Me",
  "classifications": ["AssetPacks"],
  "identity": "MyPack.Rocks",
  "name": "Rocks",
  "shortName": "mypack-rocks",
  "tags": { "type": "item" }
}
```

The pack's own licence goes in the package metadata: `PackageLicenseExpression` or `PackageLicenseFile`, or
`<license>` in a nuspec, with the file at the root of the `.nupkg` and outside `content/`. Nothing is then
copied into the user's project, where a `LICENSE.md` would collide with theirs.

### Packages a pack requires

A pack whose assets use the types of a plugin names the plugin's package in its `.sdtpl`:

```yaml
!TemplateAssetPack
Id: <new-guid>
Name: "Tiny Town tiles"
Group: AssetPacks
Requires:
    - ColorRise.Tessera        # the version that the plugin's project packs
    - Other.Package/1.2.0      # or a version written here
```

A name alone takes its version from the `StrideTemplatePackageProject` item of the template project whose
package has this id. A name without a version that matches no such item stops the build, and so does a version
that is a word, a floating version or a range (`latest`, `1.2.*`, `[1.0,2.0)`). The generator writes
the result in the pack's `template.json`, as the tag `"stride-requires": "ColorRise.Tessera/0.1.0;Other.Package/1.2.0"`.
A `template.json` written by hand has the same tag. Game Studio and `stride new` do not add a pack whose tag names
such a version.

Adding the pack adds the packages to the project that gets it, when it does not reference them yet, at any
version. Of several packs added together, the one that names the highest version of a package decides. The New Game
and *Add asset pack* windows show the packages under the pack ("adds ColorRise.Tessera 0.1.0"), and `stride new`
prints them. A tool that does not know the tag places the pack without the references.

## Architecture pointers

- **[`sources/tools/Stride.TemplateGenerator/TemplatePreprocessor.cs`](../tools/Stride.TemplateGenerator/TemplatePreprocessor.cs)** — the preprocess pipeline (sample → dotnet new template content). Pipeline steps inline-documented at the top of `Run`.
- **[`sources/tools/Stride.TemplateGenerator/Program.cs`](../tools/Stride.TemplateGenerator/Program.cs)** — `preprocess-template` and `aggregate-sdtpls` subcommand dispatch.
- **[`sources/templates/Stride.Templates.Common.targets`](Stride.Templates.Common.targets)** — shared MSBuild logic across the engine's packages (version derivation, content-versioning via `StrideSamplesVersion`, auto-pack-deploy, CI safeguards, `StrideInstallTemplate` opt-in target). It imports the general part from `Stride.Templates.Build/build/`.
- **[`sources/templates/Stride.Templates.Build/`](Stride.Templates.Build/)** — the authoring package: [`build/Stride.Templates.Build.targets`](Stride.Templates.Build/build/Stride.Templates.Build.targets) (preprocess+aggregate Exec, the marker check, `StrideTemplatePackageProject` read through an injected target, `StrideVerifyTemplates`), its props (package type and pack settings), and the project that packs them with the generator and the *New Game* platform projects.
- **[`sources/tools/Stride.TemplateGenerator/TemplateVerifier.cs`](../tools/Stride.TemplateGenerator/TemplateVerifier.cs)** — the `verify-template` command: a private `dotnet new` registry, a game made from the template, its build.
- **[`../../build/samples.proj`](../../build/samples.proj)** — standalone sample version management: `SamplesToDevEngine` / `SamplesToReleaseEngine` (flip in-repo samples between local-dev and clean), `UpgradeSamples` (full release bump: dev → asset migration → clean) and `UpgradeNewGame` (the New Game template's HDR and LDR assets, see [versioning.md](../../docs/build/versioning.md#preparing-and-releasing-the-samples)). Uses [`StrideSamplesVersion.props`](StrideSamplesVersion.props) (the content-version authority) and [`../targets/Stride.GitVersion.targets`](../sdk/Stride.Build.Sdk/Sdk/Stride.GitVersion.targets) (the `StrideGitVersion` task, shared with `package.proj`).
- **[`sources/engine/Stride.Assets/Templates/DotNetNewTemplateBridge.cs`](../engine/Stride.Assets/Templates/DotNetNewTemplateBridge.cs)** — GameStudio side: resolves the four packages (Games at the engine version, the content packages through [`ContentTemplateResolver`](../engine/Stride.Assets/Templates/ContentTemplateResolver.cs), shared by source with the CLI), installs into the editor's isolated TemplateEngine profile, registers each template as a `TemplateDotNetNewDescription` with `TemplateManager`.
- **[`sources/engine/Stride.Assets/Templates/TemplatePackageRule.cs`](../engine/Stride.Assets/Templates/TemplatePackageRule.cs)** — which third-party template packages are found, shared by source with the CLI; [`ThirdPartyTemplatePackages.cs`](../engine/Stride.Assets/Templates/ThirdPartyTemplatePackages.cs) keeps a registry in line with it, [`TemplatePackageInstaller.cs`](../engine/Stride.Assets/Templates/TemplatePackageInstaller.cs) adds and removes a package for the *Template packages* window and `stride template`.
- **[`sources/editor/Stride.Assets.Editor.Wpf/Templates/DotNetNewTemplateGenerator.cs`](../editor/Stride.Assets.Editor.Wpf/Templates/DotNetNewTemplateGenerator.cs)** — GameStudio session integration: dispatches instantiation through the registry, registers per-platform exec projects with the session post-load.

## Future work

- **One-click CLI registration on Windows** — on Linux/macOS the manual `dotnet new install` step in [End-user usage](#end-user-usage-cli) is the canonical path (no editor to integrate with). On Windows, GameStudio bundles `Stride.Templates.Games.<version>.nupkg` and could expose a settings toggle ("Register Stride templates for CLI") that runs the install on the user's behalf. Opt-in to respect user intent and avoid multi-version conflicts when 4.4 + 4.5 GameStudios coexist. GameStudio's own New-Project dialog is unaffected either way — it installs into an isolated TemplateEngine profile, not the global `dotnet new` registry.
- **Asset packs as referenced packages** — today a pack is a copy the user owns: GameStudio's New Game checkboxes (or, on the CLI, a `stride-pack-*` command run in the game library after creating the game — packs can't be a `stride-game` parameter because a template can't pull content from another package) drop the assets into the project. Later, packs could become real NuGet asset packages added as a `PackageReference` (enabled by asset URL namespacing): assets stay in the package, update with version bumps, third parties can publish their own. The dialog UX stays; only the checkbox action changes from copy to reference, and the item templates phase out with no migration (created games keep their copied assets).
- **Template store UI** — browse `Stride.Templates.Games.Starters` / `Stride.Templates.Samples` from nuget.org inside the New-Project dialog, install on-demand without manual CLI.
- **HTTP Range fetch of `templates.sdtpls`** — load just the aggregated metadata (Name/Description/Icon/Screenshots) before downloading a multi-MB nupkg, so the store UI can show rich preview cards without paying full download cost upfront.
