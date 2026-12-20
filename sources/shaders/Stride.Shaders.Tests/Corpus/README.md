# Shader corpus

`ShaderCorpusTests` compiles every known shader permutation, with the base commit of a change and with the change, and
compares the output. A compiler or shader PR either shows "no change" or lists exactly which permutations changed, and
how. Nothing generated is committed: the expected output is always what the base commit produces.

## Files

- `corpus.json`: the permutations, sorted by id. Each entry is the mixin tree given to the shader mixer (before the
  platform macros), its effect name, graphics profile, and where it was seen (a permutation seen in several sources
  is stored once). An entry also holds the code of the classes of its tree that no file has (`classes`, class name →
  code), so that it compiles without the application: see [Classes held in memory](#classes-held-in-memory). Each entry
  names the versions it was captured with (`versions`, by package upgrader name as in a project's
  `StrideUpgradeRecord`: `Stride` and its `MajorMinor.Patch`, plus those an application adds with
  `ShaderCorpusCapture.SetVersion`), so that a later Stride knows which upgrade steps it needs. They are not part of the
  id; a permutation captured by several versions keeps the newest of each. The file is `{ "format": 1, "entries": [...] }`,
  and a capture file is the same with one entry: `format` is the version of the JSON layout, and a file without it (an
  array of entries, or one entry) has format 0. A list or object that holds no object is written on one line when it
  fits in 100 columns. Written by `Stride.Shaders.CorpusCapture`. Over 512 KB, so it is listed in
  `.github/repo-file-guard/oversized-blob-allow.txt`; as text it compresses well, and git stores small changes as deltas.

RenderTests shaders (`sources/shaders/assets/SDSL/RenderTests`) are added as extra entries.

Every entry is compiled for Direct3D11 and for Vulkan: the shaders have `#if` on the graphics API, and the mixer binds
resources per register bank for Direct3D11 but with one unified scheme for Vulkan (also used by Direct3D12, Android,
iOS). `STRIDE_SHADER_CORPUS_PLATFORMS=Vulkan` (comma-separated list) compiles only some of them.

A run writes, per permutation and platform, to `<platform>/` in its folder:

- `.spvasm`: SPIR-V from the mixer, normalized (debug info removed, IDs renumbered by first use, types and constants
  named after their content),
- `.legal.spvasm`: the same after `SpirvTools.LegalizeForHlsl` (inlining, dead code removal, SSA),
- `.optimized.spvasm`: the legalized code after `spirv-opt -O --unify-const --canonicalize-ids`,
- `.reflection.txt`: constant buffers, resource bindings, input attributes,
- `.explain.txt`: the mixer's linking decisions (`ShaderMixer.Explanation`): mixin order per node, members placed in
  each node, override chain of each method,
- `.error.txt`: instead of the others, for a permutation that does not compile.

and, for the whole run:

- `hashes.txt`: one line per permutation and platform (`Direct3D11/<id>`, `Vulkan/<id>`) with a hash of each part:
  `strict` (`.spvasm` without names), `legal`, `reflection`, `explain`, or `error`,
- `uncovered.txt`: the engine shader classes (`sources/engine`, `sources/plugins`, the editor's shaders; test projects
  left out) that no permutation mixes, read from the explain dumps.

## Tests

| Test | Runs | Does |
|---|---|---|
| `CorpusEntriesRoundTrip` | always | the permutation files read back with the same hashes |
| `SaveBaseline` | explicit | compiles the corpus into the baseline folder (`STRIDE_SHADER_CORPUS_BASELINE`, default `ShaderCorpus.baseline/` next to the test assembly) |
| `MatchesBaseline` | explicit | compiles the corpus into the output folder (`STRIDE_SHADER_CORPUS_OUTPUT`, default `ShaderCorpus/` next to the test assembly), compares with the baseline, and fails on a difference |
| `ShaderCorpusMslTests` | explicit (SPIRV-Cross on Windows) | compiles every permutation for Vulkan and translates each stage to Metal (MSL) with SPIRV-Cross, as MoltenVK does on macOS and iOS, and fails on a stage that doesn't translate. It takes every core: from 15 s on a desktop to 2.5 min on a CI runner |

Explicit tests run when selected in the IDE, or from the command line with `-- xUnit.Explicit=on`.

`MatchesBaseline` writes `report.txt` (every difference and every changed line), `summary.md` (for a CI job summary),
`diff.txt` (git diff of every changed file, names-only changes included) and `changes.txt` (one line per difference,
tab-separated: id, kind of change, base and new hashes; CI compares it with what was accepted). A difference is a
permutation whose hashes changed, one added or removed, or an engine shader class that no permutation mixes but that
the baseline mixed (`uncovered`) or that is new (`new uncovered`).

A change to a widely mixed class reaches hundreds of permutations, so the summary does not start with the diff:

- The kinds of change, riskiest first: `now fails`, then `reflection` (bindings and constant buffer layouts), code that
  runs, and last the changes that keep the same code once legalized or optimized.
- The changed lines: each line added or removed, with the number of permutations that have it. Lines that only moved
  or shifted cancel out (numbered IDs, the IDs that names point to, the numbers the disassembler adds to a repeated
  name such as a constant declared twice, constant buffer offsets and sizes, member indices),
  so one source change shows as a few lines found in many permutations, at the top. Lines found in few permutations
  are listed with them in `report.txt`. Under a line, the `.sdsl` line it comes from (new sources for `+`, base sources
  for `-`), and how many other source lines also give it: many means fallout of the change, not its cause. Each run
  keeps these locations next to its `.spvasm` files (`.lines`, not hashed: a line that moved in a `.sdsl` file is not a
  change) and a copy of the `.sdsl` files they point to (`sdsl/`).
- One example diff per kind of change.

When only `strict` changed, the code is the same after legalization and only its order moved. Legalization keeps
functions and the order of declarations, so `legal` also changes when a function only moved to another mixin node, or
when two copies of a function became one: then the report says "same optimized code" if the `.optimized.spvasm` files
match (declarations compared as a set), or "optimized code differs too".

`STRIDE_SHADER_CORPUS_FILTER=<text>` limits a run to the ids containing that text (and skips the class check).

A permutation that failed in the baseline and still fails is "stale" (an old capture, e.g. of a shader that gained a
generic parameter since): reported, not a difference. A permutation that compiled before and fails now is one.

## The corpus of an application

An application can run its own corpus with the same test, from outside the repository:

- `STRIDE_SHADER_CORPUS_PATH=<file or folder>`: the corpus to compile instead of this folder's `corpus.json` (relative to
  the folder `dotnet test` runs in, or a full path). A folder is read with its subfolders: each `*.json` in it is a
  corpus file or a capture file, and a permutation found in several files is compiled once.
- `STRIDE_SHADER_CORPUS_SHADER_ROOTS=<folder>;<folder>...` (`:` between folders on Linux and macOS): more folders searched
  for its `.sdsl` files, recursively, after Stride's own (on a name clash, Stride's class wins). Their classes are not
  engine shader classes: `uncovered.txt` lists Stride's only.

The reports name a file of such a folder `@<folder name>/<path in the folder>` (`@<folder name>.2` for a second folder of
the same name) and show its lines like those of the repository. Set `STRIDE_SHADER_CORPUS_BASELINE` and
`STRIDE_SHADER_CORPUS_OUTPUT` too, so that these runs don't replace those of Stride's corpus. `build/shader-corpus-diff.ps1`
reads both variables and compiles the base with the same corpus; the base commit must know them, or it compiles Stride's
corpus. For a folder, the base commit must also read folders.

How the corpus is laid out is the application's choice. A single game can keep one `corpus.json`, like Stride. A tool
that captures the shaders of many projects can keep one file per project or per kind of shader (capture each group into
a folder of its own, then merge each folder into its own file with the tool below), or run its capture folder as it is.

## In CI

The `Shader corpus (Direct3D11)` (Windows) and `Shader corpus (Vulkan)` (Linux) jobs of `main.yml`
(`.github/workflows/test-shader-corpus.yml`) run on every PR and master push that touches the engine, the shaders or
the compiler. Each one runs `SaveBaseline` with the parent commit (for a PR, the master commit its merge commit is
based on) and `MatchesBaseline` with the commit itself, both on the commit's `corpus.json`. The job summary shows
`summary.md`; the `shader-corpus-<platform>` artifact has the whole report and `diff.txt`. The Direct3D11 job then runs
`ShaderCorpusMslTests`.

Results are cached per commit, platform and `corpus.json`: a master push saves its own, so a PR usually reuses the
result of its base and compiles only itself.

The `Shader output` job decides, and its job summary says what changed, how to review it and what to do next, with a
link to the summary of each Shader corpus job:

- no change: it passes;
- a permutation that compiled with the base commit and fails now, or an added permutation that does not compile: it
  fails, label or not. Fix it, or, if it is gone on purpose, remove it from `corpus.json` in the same PR, where its diff
  shows it;
- an added permutation that compiles (such as a new render test in `sources/shaders/assets/SDSL/RenderTests`), or a
  new engine shader class that no permutation mixes: it passes without the label, since nothing that ran before changes;
- any other change, on a PR: it fails, unless the PR has the `shader-output-change` label. A maintainer adds the label
  once the change is expected (contributors without write access can't). Adding or removing the label reruns
  `Shader output` and `Gate` (`.github/workflows/shader-corpus-label.yml`), without compiling again;
- any other change, on master: it fails unless the merged PR has the label, so a change that got in without the check
  shows on the commit that brought it.

The label accepts the changes the PR had when it was added, not any later one. Adding it records the `changes.txt` files
of the PR's last CI run (the `shader-output-accepted-pr<number>` artifact of the label workflow's run; `Shader output`
reads only artifacts of that workflow, so a PR can't record its own). A later push, force pushes included, passes if
each of its changes that needs the label is in the record with the same base and new hashes: amending a commit with
the same output passes, and so does a push that only adds permutations; a push that changes the output again fails and
lists what is new, and so does a rebase over a master change to a permutation the PR also changes. To accept again, a
maintainer removes the label and adds it back. A record that expired, or a label added before the Shader corpus jobs
ran, also needs that.

The comparison relies on a commit always compiling the same way, since a PR's base result comes from the cache, compiled
on another runner. `.github/workflows/shader-corpus-determinism.yml` checks it every week (and on **Run workflow**): it
compiles the newest master commit that has a cached result again and fails on any difference, which would otherwise show
as changes of PRs that did not make them.

## Workflow for a change

Before pushing, see what the CI jobs will report:

```
pwsh build/shader-corpus-diff.ps1 [-Base <commit>] [-Platforms Vulkan]
```

It compiles the corpus with the base (default: where the branch left `origin/master`) in a worktree of its own (default
`<repository>.corpus/`, kept for the next run on the same base), then with the working tree, and prints where
`report.txt` and `diff.txt` are. The worktree can be removed with `git worktree remove <repository>.corpus/tree`.

By hand, the same from the repository root (`dotnet test` builds the test project first):

1. On the base commit, save a baseline. It is kept next to the test assembly, so it survives a branch switch.

   ```
   dotnet test sources/shaders/Stride.Shaders.Tests --filter "FullyQualifiedName~ShaderCorpusTests.SaveBaseline" -- xUnit.Explicit=on
   ```

2. On the change, compare with the baseline:

   ```
   dotnet test sources/shaders/Stride.Shaders.Tests --filter "FullyQualifiedName~ShaderCorpusTests.MatchesBaseline" -- xUnit.Explicit=on
   ```

   Read `report.txt` and `diff.txt` in `ShaderCorpus/` next to the test assembly (on Windows,
   `bin/Tests/Stride.Shaders.Tests/Windows-Direct3D11/Debug/ShaderCorpus/`).

If the output changed on purpose, say in the PR which permutations changed and why: a maintainer adds the
`shader-output-change` label after reading the diff.

## Refreshing the corpus

Refresh the corpus after rendering or material changes, and when the corpus check reports a new engine shader that no
permutation mixes. A compiler PR should not need a refresh, and no PR has to wait for one.

The corpus is rebuilt from empty, out of what the current code really compiles, by the
[**Refresh Shader Corpus**](https://github.com/stride3d/stride/actions/workflows/refresh-shader-corpus.yml) workflow
(`.github/workflows/refresh-shader-corpus.yml`). It runs every Monday on master: when the corpus changed, it opens the
PR "Refresh the shader corpus", or updates it if it is still open. So a missed refresh is caught within a week, and a
shader no permutation mixes gets in once a sample or a test compiles it. It can also be started by hand, on any
branch that has the file: **Run workflow** on its page (needs write access), or
`gh workflow run refresh-shader-corpus.yml --repo stride3d/stride --ref <branch> -f open-pr=true`. It:

- runs with capture on the samples (`test-enduser.yml`, Windows Direct3D11 leg), the editor (`test-gamestudio-screenshots.yml`,
  Direct3D11 leg) and the game test suites (`test-windows-game.yml`, Direct3D11 leg, all of
  `sources/Stride.Tests.Game.Desktop.slnf`), each with its `capture-shader-corpus` input. `Stride.Engine.Tests` has
  `RenderFeatureTests` for the features no sample uses (MSAA, ambient occlusion, depth of field, local reflections,
  temporal anti-aliasing, cubemap backgrounds),
- adds the effects listed in the two `EmbeddedEffects.yaml` of `Stride.Graphics` (the bytecode embedded in
  `SpriteBatch`, `UIBatch`, `PrimitiveQuad` and the text renderer, which runtime never compiles),
- writes `corpus.json` and uploads it as the `shader-corpus-refresh` artifact (or opens a PR with `open-pr`). The run
  summary lists the permutations per source. Both sides of the corpus check of that PR use the new `corpus.json`, so it
  shows no change.

Game tests, end-user sample tests and Game Studio opt in at startup. Set `STRIDE_SHADER_CORPUS_CAPTURE=<folder>`
before launching one of these hosts to record its effect permutations. `STRIDE_SHADER_CORPUS_TAG=<source name>`
can label the entries. The default tag is the test suite for a game test and the entry assembly name for other hosts.
A host that runs several applications in one process, each with a game of its own, tags each one with the
`ShaderCorpusSource` of its effect compiler (`EffectSystem.Compiler`). Each tag gets its own file for a permutation
that several applications compile, and reading the folder merges them into one entry with every tag as a source.

Games opt in from their own code. In a diagnostic build, call
`Stride.Shaders.Compiler.ShaderCorpusCapture.Enable("shader-corpus")` before starting the game, or call
`Enable()` to take the directory from `STRIDE_SHADER_CORPUS_CAPTURE`. Review the JSON files before sharing them
because they can contain shader source (see below).

The recorder writes the mixin tree before the platform macros, so the tests can replay it on every platform.

### Classes held in memory

An application can register shader classes that no file holds, with `ShaderSourceManager.AddShaderSource` (VL.Fuse does
it for the shaders it generates), and mix them by name. The recorder stores the code of each such class the tree mixes,
and of each such class their code names (a parent, a composition), in the `classes` of the entry. The code is part of
the permutation: the same tree with other code is another entry. The test compiles these classes from that code, each
entry with its own (two entries can hold different code under one name), and the reports name them
`@entry/<hash of the code>/<class>.sdsl`. A `ShaderClassString` holds its code in the tree itself, so the entry
keeps it in its mixin, and the test compiles it as the engine does: for that effect only. A class that comes from a file, the application's included, is stored by
name only: run its corpus with `STRIDE_SHADER_CORPUS_SHADER_ROOTS`.
Asset builds exclude replays of old effect logs from the capture. To cover a feature the capture run never reaches,
add a scenario in a fixture or an engine test.

The tool builds `corpus.json` from empty out of the sources it is given. `--corpus` takes an existing `corpus.json` (or a
folder of corpus files), `--embedded` `EmbeddedEffects.yaml` files or folders, `--capture` capture folders (searched
recursively). To rebuild the corpus locally:

```
dotnet run --project sources/tools/Stride.Shaders.CorpusCapture -- --embedded sources/engine/Stride.Graphics --capture <folder> [--capture <folder>...]
```

To add captures to the committed corpus instead (for example from a new scenario, run locally with capture on):

```
dotnet run --project sources/tools/Stride.Shaders.CorpusCapture -- --corpus sources/shaders/Stride.Shaders.Tests/Corpus/corpus.json --capture <folder>
```

Then commit `corpus.json`.
