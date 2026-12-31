# Instructions for coding agents

Stride is a C# game engine with its editor, Game Studio. This file lists the rules that the code around you does not show. Some folders have an `AGENTS.md` of their own with rules for that area, such as [sources/shaders](sources/shaders/AGENTS.md) and [sources/engine/Stride.Graphics](sources/engine/Stride.Graphics/AGENTS.md).

When you review a pull request, also follow [REVIEW.md](REVIEW.md).

## Working

- Fix the root cause, not the symptom. Ask why the bad state happens at all, and follow the callers. Add a defensive guard only when it has a reason of its own.
- When an approach turns out hard, don't drop it or revert it quietly: say what you tried and what is left.
- Search with your own search tool, `git grep`, or `rg` when it is installed. `grep -r` and `find` read every `bin` and `obj` folder, which takes minutes on Windows.

## Build and test

- How to build: [docs/build/README.md](docs/build/README.md). How the build works: [docs/build/SDK-GUIDE.md](docs/build/SDK-GUIDE.md).
- On Windows, the engine builds the graphics APIs listed in `StrideGraphicsApis` in `build/Stride.Local.props`: only `Direct3D11` when it is not set. To run games on other APIs, set the list there once (the file has it as a comment), for example to `Direct3D11;Direct3D12;Vulkan`, or `All` for the three. Android, iOS and Linux builds take Vulkan from any list. Never pass `-p:StrideGraphicsApis=...` to a local build: each new value recompiles the whole engine, and the dev packages then hold only those APIs. A game built for an API that is not in the packages runs another one, without any error.
- `build/Stride.Local.props` holds the local settings of the checkout. Git ignores it, and the first build creates it from [Stride.Local.props.template](sources/sdk/Stride.Build.Sdk/Sdk/Stride.Local.props.template). A change there stays when you switch branches, and `git status` does not show it: when you change it, say so in your report. Don't change it back by yourself: that recompiles the whole engine again.
- Each checkout builds its packages as `X.Y.Z-devN`, with a number `N` of its own. Before you set the Stride version of a game, a sample or a test project, read [versioning.md](docs/build/versioning.md#per-checkout-dev-versions--devn): it must be this checkout's version, and a `-devN` version is never committed.
- A game sees an engine change only through those packages. Before you run a game on an engine change, read [Running a Sample Against Your Local Build](docs/build/README.md#running-a-sample-against-your-local-build): what to rebuild depends on the package mode.
- On Windows, a game test project (one that uses the `Stride.Build.Sdk.MultiPlatform.Tests` SDK) builds once for every API of that list, into `bin/Tests/<project>/Windows/<Config>/`, with the engine DLLs of each API in a subfolder. Pick the API of a run with `STRIDE_GRAPHICS_API`, for example `dotnet test -e STRIDE_GRAPHICS_API=Vulkan`; without it, the run takes `StrideTestDefaultGraphicsApi` when `build/Stride.Local.props` sets it, else Direct3D11, else the first API the build holds.
- To build the test projects for some APIs of that list only, pass `-p:StrideTestGraphicsApis=<Api>` (for example `Vulkan`) to `dotnet build`. It changes only the test projects, also when `StrideGraphicsApis` is on the command line. An API that is not in `StrideGraphicsApis` is an error: the engine and the asset compiler are built for that list.
- Tests of the internals or native objects of one backend go in `Stride.Graphics.Tests.Backend`, which is built once per API into `bin/Tests/Stride.Graphics.Tests.Backend/Windows-<Api>/`: pass `-p:StrideTestGraphicsApis=<Api>` to both `dotnet build` and `dotnet test` there. The other test assemblies run on every API, so they get no `STRIDE_GRAPHICS_API_*` define: check `GraphicsDevice.Platform` at run time instead.
- Each test project has its own copy of the engine DLLs under `bin/Tests/<project>/`. Rebuilding `Stride.Graphics` alone does not update that copy: rebuild the test project before you decide that a test failure is a bug.
- Check exit codes and test counts. A `dotnet test --filter` that matches no test still exits with 0. Some test projects set `EnableDefaultItems` to `false` (for example `Stride.Assets.Tests`), so a new test file there needs its own `<Compile>` item, or it never runs.
- When two checkouts of Stride build at the same time, the shared compiler server can run the shader source generator of the other checkout. Build with `-p:UseSharedCompilation=false` in that case. Don't run `dotnet build-server shutdown`: other builds use the server.
- Packaging tests (`tests/enduser/Stride.Packaging.Tests`) need real packages: build and run them with `-p:StrideRedirectPackages=false`.
- To try a change in Game Studio, use [build/tools/sandbox](build/tools/sandbox/README.md). It runs Game Studio in Windows Sandbox, a clean Windows, off the user's desktop. A script clicks in it, takes pictures, reads the log and runs the game. Ask the user before your first `start` in a task: it needs Windows Sandbox turned on, and while it runs it takes 16 GB of memory and the GPU. `stop` it when the task no longer needs it.
- Linux: build and test in a clone inside the Linux file system, never in a Windows checkout through `/mnt/c`, and never copy a Windows checkout into Linux (its files have CRLF line endings there). See [Linux and WSL](docs/build/README.md#building-and-testing-on-linux-wsl).

## Tests

A test is code that everyone builds, runs and maintains. Add one only where it would catch a real bug that comes back. For a fix of a few lines, that is usually one small test, or none.

- A bug fix gets a test when the bug already came back once (`git log` shows a change that broke it), when it depends on order, on state across calls or on several parts working together, or when a reader of the fix could not tell from the code what goes wrong.
- The test goes through the public API or the path that failed for the user (load, compile, build, upgrade), and fails without the fix. Keep it to the case that broke, not every variant.
- Don't add a test that restates the code: a one-line null check, a mapping table, a constant or setting value, the text of a message.
- Don't change the code only to make a test possible: a new overload, a member made `internal` for the test, a method moved out of the code that uses it, a new test package.
- Don't add a test that another test already covers, that tests code about to be removed, or that could fail at random (timeouts, timing, hardware or OS features the CI machines may not have).
- When you add no test, say in the pull request how you checked the fix: a repro, the app, a crash dump.

## Code

- Comments describe the code as it is now. Don't write the story of the change in the code: what the previous code did, the bug it caused, how it was found, issue numbers. That goes in the commit message or the pull request. When a reason is not obvious from the code, give it in one or two lines. A comment may say why the code does not do something obvious ("no lock: only called from the main thread"), when a reader would otherwise add it.

  For example, this comment of 9 lines about why adapters "used to be skipped" for having no display output, about hybrid laptops and about the full-screen path, became one line:

  ```csharp
  // Software rasterizers (WARP, Basic Render Driver, llvmpipe) only when asked for, or when nothing else is there.
  ```
- XML documentation: a one-sentence `<summary>` on public members. Add `<remarks>` only for something a caller must know.
- Write idiomatic C#. Don't use `#region`.
- New `.cs` files start with this header. Older files also name Silicon Studio: don't copy that line.

  ```csharp
  // Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
  // Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
  ```
- Never use a regular expression to read or change XML (including `.csproj` and `.props` files) or YAML (including asset files and `.sdpkg`). Use a real parser, such as `System.Xml.Linq` or `Stride.Core.Yaml`.
- A change of public API that a machine can fix in user code gets a code upgrader ([sources/engine/Stride.Assets/CodeUpgrade](sources/engine/Stride.Assets/CodeUpgrade), registered in `StridePackageUpgrader`), even when the compile error already shows the fix. The exception is an API of a feature that already stopped working: there the compile error is the notice.
- An upgrade step, a breaking change that no upgrade step makes (a "Needs your review" section, as a `####` under its `### <Area>`), or a diagnostic code gets its page or section in [docs/upgrade/](docs/upgrade/) or [docs/diagnostics/](docs/diagnostics/) in the same commit: see [docs/README.md](docs/README.md). A "Needs your review" section starts with a line `Since Stride X.Y.Z`, the version in `SharedAssemblyInfo.cs`. Each section of the upgrade guide, step or "Needs your review", ends with a line `Changed by [#N](https://github.com/stride3d/stride/pull/N).` that cites the pull requests that made it. Its first sentence (after the `Since Stride` line) says what changed (from what to what, or what was removed): the release notes show that sentence as the summary of the section, so the background comes after it.

## Commits and pull requests

- Fill the pull request template. In "PR Details", write the problem, the fix and how it was tested, as short sections. Make the length fit the change: a few lines for a small fix. Put long material (measurements, design notes) in the linked issue, not in the pull request. Don't repeat what the diff shows.
- Gold images of the graphics tests come from CI ([test-gold-gen.yml](.github/workflows/test-gold-gen.yml)), never from a local render. Put the gold update in the commit that changed the image, so `git bisect` still works.
- Write pull requests, docs and comments in plain, simple English. Stride's contributors come from many countries.
