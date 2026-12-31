# GPU Regression Testing

Stride uses image comparison tests to validate rendering across graphics APIs. Each test renders a scene, captures a screenshot, and compares it against a reference ("gold") image stored in the `tests/` directory.

## Graphics APIs and Launch Profiles

Test projects have two kinds of launch profiles:

- **GPU profiles** (Direct3D11, Direct3D12, Vulkan) — run on your actual GPU. Results depend on your specific GPU and driver version, so gold images may not match. These are useful for local development and visual inspection, but are not used in CI.
- **Software profiles** (D3D11 WARP, D3D12 WARP, Vulkan Lavapipe) — run on CPU-based software renderers. These produce nearly deterministic output regardless of GPU hardware, making them suitable for CI. Gold images in the repository are generated with these renderers.

To select a profile, use the launch profile in your IDE. On Windows, one build of a test project holds every graphics API of `StrideGraphicsApis` (in `build/Stride.Local.props`): the `STRIDE_GRAPHICS_API` environment variable picks the API of a run, for example `dotnet test -e STRIDE_GRAPHICS_API=Vulkan`. Without it, the run takes `StrideTestDefaultGraphicsApi` of `build/Stride.Local.props`, else Direct3D11.

In Visual Studio (Test Explorer and the launch profiles), and for a test executable you start yourself, choose the API with `StrideTestDefaultGraphicsApi`, for example `<StrideTestDefaultGraphicsApi>Vulkan</StrideTestDefaultGraphicsApi>`. It must be one of `StrideGraphicsApis`. Like any change of `build/Stride.Local.props`, a change there makes the next build compile every project again, as the file is imported by all of them. An environment variable of the same name only rebuilds the test projects (restart Visual Studio after you set it). A Visual Studio build only updates the engine assemblies of that API: the subfolders of the other APIs keep what an earlier `dotnet build` put there.

To build the test projects for some APIs of `StrideGraphicsApis` only, set `StrideTestGraphicsApis`, for example `-p:StrideTestGraphicsApis=Vulkan`. It wins over `StrideGraphicsApis` in the test projects, wherever each is set, but each of its APIs must be in `StrideGraphicsApis`: the engine and the asset compiler are built for that list, and another API is an error. It is also how to choose the API of `Stride.Graphics.Tests.Backend`, which is built for one API.

### Running Tests in Batch (Test Explorer / CLI)

Tests default to **software rendering** — no configuration needed. Visual Studio Test Explorer and `dotnet test` will use WARP/Lavapipe automatically, matching the gold images in the repository.

To force tests onto your real GPU instead, use the runsettings file:

**Visual Studio:** Test > Configure Run Settings > Select Solution Wide runsettings File > `tests/gpu.runsettings`

**CLI:** `dotnet test --settings tests/gpu.runsettings`

This sets `STRIDE_TESTS_GPU=1`, which skips software rendering. Note that GPU results are hardware-dependent and gold images may not match.

## Software Renderers

### Vulkan — Lavapipe

[Lavapipe](https://docs.mesa3d.org/drivers/llvmpipe.html) is Mesa's CPU-based Vulkan driver (the Vulkan front-end of `llvmpipe`). The `Stride.Dependencies.Lavapipe` NuGet package provides the software-Vulkan driver (`vulkan_lvp.dll` and its ICD JSON) for Windows (x64 and arm64), Linux x64 and macOS arm64, built from Mesa source in the `dep-lavapipe.yml` workflow of [stride3d/stride-deps](https://github.com/stride3d/stride-deps).

Gold images are stored under `tests/baselines/<TestProject>/Windows.Vulkan/Lavapipe/` (and `Linux.Vulkan/Lavapipe/`, plus `Android.Vulkan/Lavapipe-LinuxHost/` for the emulator, which CI runs on a Linux host).

Lavapipe is included automatically when the build holds Vulkan. When software rendering is active (the default), the test framework invokes the package's module initializer, which sets `VK_DRIVER_FILES` so the Vulkan loader picks Lavapipe — no registry or environment setup needed locally. This path is desktop-only (Windows/Linux/macOS); Android and iOS get Vulkan from the emulator/device.

### macOS / iOS — MoltenVK

macOS defaults to the **real GPU** via [MoltenVK](https://github.com/KhronosGroup/MoltenVK) (Vulkan-on-Metal), since that's the real-world Apple renderer; its gold lives under the chip of the CI runners, `macOS.Vulkan/Apple M1/`, and a Mac with another chip compares against it. Set `STRIDE_TESTS_GPU=0` to force macOS onto Lavapipe instead. iOS uses MoltenVK on-device (`iOS.Vulkan/MoltenVK/`).

### Direct3D — WARP

[WARP](https://learn.microsoft.com/en-us/windows/win32/direct3darticles/directx-warp) (Windows Advanced Rasterization Platform) is Microsoft's software rasterizer for Direct3D. It is built into Windows and requires no additional packages.

Gold images are stored under `tests/baselines/<TestProject>/Windows.Direct3D11/WARP/` and `tests/baselines/<TestProject>/Windows.Direct3D12/WARP/`.

## CompareGold Tool

A visual comparison tool for reviewing gold image differences:

```bash
# Launch (opens browser at http://localhost:5505)
tests\compare-gold.cmd

# Or directly:
dotnet run --project tests/infra/Stride.CompareGold
```

### Features

- **Treeview** with test suites as collapsible groups
- **Side-by-side comparison** with color-coded diff overlay (blue=noise, green=minor, yellow=noticeable, red=significant)
- **Pixel inspector** on hover — zoomed RGB values for all images
- **Synchronized zoom/pan** across gold, source, and diff
- **CI artifact download** — fetch test output from GitHub Actions runs (requires [gh CLI](https://cli.github.com/))
- **Promote** selected images to gold with one click

### Workflow

1. Run tests locally or on CI — failing tests save output to `tests/local/`
2. Launch CompareGold — it auto-loads local output
3. Review differences — expand rows for side-by-side comparison
4. Promote accepted images to gold
5. Commit the updated gold images

## Generating Gold Images

Gold images should be generated using the **software renderers** to ensure they are reproducible in CI. Run the tests locally with the software renderer profile and commit the resulting screenshots.

Important: gold images must be generated with the **same Lavapipe build** used in CI. The `Stride.Dependencies.Lavapipe` NuGet package is built from Mesa source (see `.github/workflows/dep-lavapipe.yml` of [stride3d/stride-deps](https://github.com/stride3d/stride-deps)) so local and CI binaries are identical. A different Mesa/Lavapipe build may produce subtly different images due to compiler flags and CPU-specific floating-point behavior.

### Generating Gold Across All Platforms (CI)

Locally you can only produce Windows and Linux gold. To generate gold for **every** platform/API at once — including macOS (MoltenVK) and Android (emulator) — dispatch the [`test-gold-gen.yml`](../.github/workflows/test-gold-gen.yml) workflow (Actions tab → "Test Gold Generation" → Run workflow, or via the `gh` CLI). It runs the same reusable per-platform test workflows the PR gate uses, gathers every platform's rendered output into one downloadable `gold-images` artifact, and optionally promotes it.

```bash
# Generate gold for one test across all platforms and commit it to the branch
gh workflow run test-gold-gen.yml --repo <owner>/stride --ref <branch> \
  -f project=sources/engine/Stride.Graphics.Tests/Stride.Graphics.Tests.csproj \
  -f test-filter=FullyQualifiedName~TestStaticSpriteFont \
  -f update-gold=auto
```

(PowerShell: put it on one line, or use backtick `` ` `` continuations — `\` is bash-only.)

Key inputs — all four platforms default to on:

- `project` / `test-filter` — narrow the build+run to one suite / one test; blank runs the whole GPU solution.
- `graphics-api` — blank = all three Windows APIs, or pick one.
- `update-gold` — `none` (artifact only), `auto` (commit to the branch), `amend` (fold into the last commit; force-pushes), `pr` (open a PR). The default branch always lands via PR.
- `dedup-gold` — also drop redundant existing gold.
- `save-all-renders` — save every render, also the ones that match their gold (`STRIDE_TESTS_FORCE_SAVE_IMAGE=1`), and land them with `regen` instead of `promote`, to regenerate all gold rather than only what fails. `regen` replaces the gold of each image that ran in each lane that ran it, so gold that drifted within thresholds is renewed and gold the fallback now covers goes; an image whose pixels did not change keeps its old file, and its variants of other CPUs too. Locally: `dotnet run --project tests/infra/Stride.CompareGold -- regen --source <owner>:<run id>`.

Generating brand-new gold makes the platform jobs go **red** ("reference image missing") — that's expected. The `gather` job always runs; download its `gold-images` artifact (or point CompareGold at the run) to review. Promotion is tolerance-aware — the same per-pixel compare the tests use — so a render within tolerance of a higher-priority API's gold is covered by fallback instead of committed as near-identical gold.

### Linux

Linux gold images come from the workflow above, like the others. To run the tests on Linux yourself, build and run them in a clone inside WSL: see [Building and Testing on Linux (WSL)](../docs/build/README.md#building-and-testing-on-linux-wsl).

## Dealing with Flaky Tests

Lavapipe is generally deterministic, but some tests can be flaky due to sub-pixel rasterization differences. Common symptoms:

- A single edge pixel flickers between two values across runs
- Very thin geometry or text renders slightly differently

To fix flaky tests:

1. **Adjust the camera** — nudge the camera position slightly so geometry edges don't land exactly on pixel boundaries.
2. **Avoid sub-pixel edges** — ensure test geometry is large enough that a 1-pixel shift doesn't matter.
3. **Check determinism** — run the test 10+ times locally to confirm it produces identical output every time before committing new gold images.

## CI Workflow

The CI workflow (`.github/workflows/test-windows-game.yml`) does the following for Vulkan tests:

1. Restores NuGet packages with `StrideGraphicsApi=Vulkan` to pull the Lavapipe package
2. Registers the Lavapipe ICD in the Windows registry — but only so the **asset compiler** has a Vulkan device at build time (Skybox compilation). The runtime tests instead rely on the `Stride.Dependencies.Lavapipe` module initializer, which sets `VK_DRIVER_FILES`.
3. Builds the test projects
4. Runs the tests, comparing rendered output against the gold images

## GPU Validation

Tests automatically assert zero GPU validation errors and warnings after each test run. The Vulkan validation layer (Khronos) and D3D12 debug layer are enabled when running in debug mode.

Requirements:

- **Vulkan**: the [Vulkan SDK](https://vulkan.lunarg.com/), 1.4.370 or later for GPU-assisted validation (`STRIDE_VULKAN_GPU_VALIDATION=1`)
- **Direct3D 11**: the Windows optional feature "Graphics Tools"
- **Direct3D 12**: nothing to install, the build copies the debug layer

If a test triggers a known false positive from the validation layer, you can suppress it with the `[AllowGpuValidationError]` attribute:

```csharp
[AllowGpuValidationError(GraphicsPlatform.Vulkan,
    "substring of the validation error message",
    Reason = "Explanation of why this is a false positive")]
public class MyTests : GameTestBase { }
```

Prefer fixing the root cause over suppressing errors.
