# Stride Build System (SDK)

The Stride build system is a set of four MSBuild SDKs (props and targets) under `sources/sdk/`. Every project imports them directly from source (see [How Projects Import the SDK](#how-projects-import-the-sdk)); they are not NuGet packages.

## SDKs

| SDK | Purpose |
|---------|---------|
| **Stride.Build.Sdk** | Base SDK for all Stride projects. Platform detection, target frameworks, graphics API multi-targeting, assembly processor, native dependencies, shader support. |
| **Stride.Build.Sdk.Editor** | Composes `Stride.Build.Sdk`. Adds `StrideEditorTargetFramework` and `StrideXplatEditorTargetFramework`. |
| **Stride.Build.Sdk.Tests** | Composes `Stride.Build.Sdk.Editor`. Adds xunit packages, test infrastructure, launcher code, and asset compilation support. |
| **Stride.Build.Sdk.MultiPlatform.Tests** | Composes `Stride.Build.Sdk.Tests` for tests that run on several platforms (multi-TFM, from `$(StridePlatforms)`). |

### Hierarchy

```
Stride.Build.Sdk (base: platform, graphics, assembly processor, shaders)
  +-- Stride.Build.Sdk.Editor (adds editor framework properties)
        +-- Stride.Build.Sdk.Tests (adds xunit, test infrastructure, asset compilation)
              +-- Stride.Build.Sdk.MultiPlatform.Tests (multi-platform tests)
```

Each SDK internally imports `Microsoft.NET.Sdk` (internal chaining pattern, same approach as `Microsoft.NET.Sdk.Web`). A project imports a single SDK.

---

## How Projects Import the SDK

All Stride projects import the SDK files directly from source:

```xml
<Project>
  <Import Project="$([MSBuild]::GetDirectoryNameOfFileAbove($(MSBuildProjectDirectory), 'Directory.Build.props'))/sdk/Stride.Build.Sdk/Sdk/Sdk.props" />

  <PropertyGroup>
    <TargetFrameworks>$(StrideRuntimeTargetFrameworks)</TargetFrameworks>
  </PropertyGroup>

  <Import Project="$(StrideRoot)sources/sdk/Stride.Build.Sdk/Sdk/Sdk.targets" />
</Project>
```

The **props import** uses `GetDirectoryNameOfFileAbove` — a static MSBuild function that locates the nearest `Directory.Build.props` without relying on any pre-set property (see [How $(StrideRoot) is set](#how-strideroot-is-set) for why this is necessary).

The **targets import** uses `$(StrideRoot)` because `Directory.Build.props` has already been evaluated by that point.

Projects used `<Project Sdk="Stride.Build.Sdk">` before (see [History](#history)).

### Why direct imports?

The `Sdk="..."` attribute triggers MSBuild SDK resolution before any target runs, so a missing package prevents the solution from opening in Visual Studio. With direct imports, `.props` and `.targets` files are loaded from their source location — edits take effect immediately with no rebuild or cache clear.

### How $(StrideRoot) is set

`sources/Directory.Build.props` defines:

```xml
<StrideRoot>$(MSBuildThisFileDirectory)../</StrideRoot>
```

`$(MSBuildThisFileDirectory)` evaluates to the directory of `Directory.Build.props` itself — i.e., `sources/`. So `$(StrideRoot)` becomes the repo root.

**Bootstrap constraint:** `Directory.Build.props` is auto-discovered during `Microsoft.Common.props` evaluation, which happens inside `Microsoft.NET.Sdk/Sdk.props` — which is itself imported inside `Stride.Build.Sdk/Sdk/Sdk.props`. This means `$(StrideRoot)` is **not yet set** when MSBuild evaluates the opening props `<Import>` in a project file, because loading `Sdk.props` is precisely what triggers `Directory.Build.props` discovery.

The props import therefore uses a static MSBuild function that needs no pre-set property:

```xml
<Import Project="$([MSBuild]::GetDirectoryNameOfFileAbove($(MSBuildProjectDirectory), 'Directory.Build.props'))/sdk/Stride.Build.Sdk/Sdk/Sdk.props" />
```

By the time the project file reaches the closing targets `<Import>`, `Directory.Build.props` has been evaluated and `$(StrideRoot)` is available:

```xml
<Import Project="$(StrideRoot)sources/sdk/Stride.Build.Sdk/Sdk/Sdk.targets" />
```

### History

The SDKs were first NuGet packages, used as `<Project Sdk="Stride.Build.Sdk">` ([#3085](https://github.com/stride3d/stride/pull/3085)). MSBuild resolves such an SDK before any project file loads, so the packages had to be built into the NuGet cache before Visual Studio could open the solution. Commit `11de67077d` switched every project to direct imports, and the package projects were removed later. To revisit package-style SDKs, start from those two.

---

## Project Examples

### Runtime library

```xml
<Project>
  <Import Project="$([MSBuild]::GetDirectoryNameOfFileAbove($(MSBuildProjectDirectory), 'Directory.Build.props'))/sdk/Stride.Build.Sdk/Sdk/Sdk.props" />
  <PropertyGroup>
    <TargetFrameworks>$(StrideRuntimeTargetFrameworks)</TargetFrameworks>
    <StrideAssemblyProcessor>true</StrideAssemblyProcessor>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Stride.Core\Stride.Core.csproj" />
  </ItemGroup>
  <Import Project="$(StrideRoot)sources/sdk/Stride.Build.Sdk/Sdk/Sdk.targets" />
</Project>
```

### Editor / tool project

```xml
<Project>
  <Import Project="$([MSBuild]::GetDirectoryNameOfFileAbove($(MSBuildProjectDirectory), 'Directory.Build.props'))/sdk/Stride.Build.Sdk.Editor/Sdk/Sdk.props" />
  <PropertyGroup>
    <TargetFramework>$(StrideEditorTargetFramework)</TargetFramework>
  </PropertyGroup>
  <Import Project="$(StrideRoot)sources/sdk/Stride.Build.Sdk.Editor/Sdk/Sdk.targets" />
</Project>
```

### Test project

```xml
<Project>
  <Import Project="$([MSBuild]::GetDirectoryNameOfFileAbove($(MSBuildProjectDirectory), 'Directory.Build.props'))/sdk/Stride.Build.Sdk.Tests/Sdk/Sdk.props" />
  <PropertyGroup>
    <TargetFramework>$(StrideXplatEditorTargetFramework)</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\Stride.Core\Stride.Core.csproj" />
  </ItemGroup>
  <Import Project="$(StrideRoot)sources/sdk/Stride.Build.Sdk.Tests/Sdk/Sdk.targets" />
</Project>
```

A test that must run on multiple platforms imports `Stride.Build.Sdk.MultiPlatform.Tests` instead and declares `<TargetFrameworks>$(StrideTestTargetFrameworks)</TargetFrameworks>` (the `…MacOS` variant to also build `net10.0-macos`). That set is computed from `$(StrideTestPlatforms)` — see [Property Evaluation Order](#property-evaluation-order).

---

## SDK File Structure

```
sources/sdk/
+-- Stride.Build.Sdk/
|   +-- Stride.PackageMetadata.props           # NuGet metadata shared by the engine packages
|   +-- nuget-icon.png                         # Icon of the engine packages
|   +-- Sdk/
|       +-- Sdk.props                          # Entry point (before project file)
|       +-- Sdk.targets                        # Entry point (after project file)
|       +-- Stride.Frameworks.props            # Framework constants (net10.0, net10.0-android, ...)
|       +-- Stride.Frameworks.targets          # Per-TFM StrideTargetFramework; StridePlatform from Stride.Core.Platform.targets
|       +-- Stride.Platform.props              # StrideHostPlatform, output paths, runtime TargetFrameworks sets
|       +-- Stride.Platform.targets            # Platform-specific compiler defines
|       +-- Stride.Graphics.props              # Default graphics APIs per platform
|       +-- Stride.Graphics.targets            # Graphics API defines and UI framework
|       +-- Stride.GraphicsApi.InnerBuild.targets  # Multi-API inner build dispatch
|       +-- Stride.AssemblyProcessor.targets   # IL post-processing
|       +-- Stride.Dependencies.targets        # Native libraries (StrideNativeLib)
|       +-- Stride.CodeAnalysis.targets        # Code analysis rules
|       +-- Stride.PackageInfo.targets         # NuGet metadata, versioning
|       +-- Stride.NuGetVersion.props          # Package version from SharedAssemblyInfo.cs
|       +-- Stride.GitVersion.targets          # Release version + git metadata (package.proj)
|       +-- Stride.WorktreeVersion.targets     # Per-checkout dev version suffix
|       +-- Stride.RedirectPackages.targets    # Dev-redirect package stubs (StrideRedirectPackages=true)
|       +-- Stride.AutoPackDeploy.targets      # Auto-pack into bin/packages
|       +-- Stride.NativeBuildMode.props       # Clang/MSVC selection
|       +-- Stride.DisableBuild.targets        # Empty targets for build skip
|       +-- Stride.ruleset                     # Code analysis ruleset
+-- Stride.Build.Sdk.Editor/
|   +-- Sdk/
|       +-- Sdk.props                          # Imports Stride.Build.Sdk + editor frameworks
|       +-- Sdk.targets                        # Passthrough to Stride.Build.Sdk
|       +-- Stride.Editor.Frameworks.props     # Editor framework definitions
+-- Stride.Build.Sdk.MultiPlatform.Tests/
|   +-- Sdk/
|       +-- Sdk.props                          # Sets StrideMultiPlatformTest, imports Stride.Build.Sdk.Tests
|       +-- Sdk.targets                        # Passthrough to Stride.Build.Sdk.Tests
+-- Stride.Build.Sdk.Tests/
|   +-- Sdk/
|       +-- Sdk.props                          # Test defaults, output paths
|       +-- Sdk.targets                        # xunit packages, shader support, launchers
|       +-- LauncherGame.Desktop.cs            # Test launcher for graphics tests
|       +-- LauncherSimple.Desktop.cs          # Test launcher for simple tests
+-- Stride.Build.Tasks/                        # The MSBuild tasks of the targets (see "Build Tasks")
```

---

## Property Evaluation Order

This is the most important concept for understanding and modifying the SDK.

When MSBuild loads a Stride project, it evaluates files in this strict order:

```
Phase 1: Stride.Build.Sdk/Sdk/Sdk.props       <-- BEFORE project file
                |
Phase 2: YourProject.csproj              <-- User properties
                |
Phase 3: Stride.Build.Sdk/Sdk/Sdk.targets     <-- AFTER project file
```

### What this means

| Location | Can see .csproj properties? | Use for |
|----------|---------------------------|---------|
| Sdk.props | No | Default values, framework constants |
| .csproj | Yes (own + Sdk.props) | User configuration |
| Sdk.targets | Yes (all) | Conditional logic, derived properties, build targets |

### Correct patterns

```xml
<!-- Sdk.props: Set defaults (user hasn't defined anything yet) -->
<StrideCodeAnalysis Condition="'$(StrideCodeAnalysis)' == ''">false</StrideCodeAnalysis>

<!-- .csproj: Override defaults -->
<StrideCodeAnalysis>true</StrideCodeAnalysis>

<!-- Sdk.targets: Act on final value (user's value is visible) -->
<PropertyGroup Condition="'$(StrideCodeAnalysis)' == 'true'">
  <EnableNETAnalyzers>true</EnableNETAnalyzers>
</PropertyGroup>
```

> Framework selection is the exception that proves the rule: because consuming a user flag in `.targets` is awkward, runtime/test projects instead **declare `<TargetFrameworks>` explicitly** from a set the SDK precomputes at props time (`StrideRuntimeTargetFrameworks` / `StrideTestTargetFrameworks`), so there is no user flag to consume late.

### Rules of thumb

- Properties that **set defaults** -> Sdk.props
- Properties that **check user values** or **compute derived values** -> Sdk.targets
- Build **targets and tasks** -> Sdk.targets

### Full import order

```
Stride.Build.Sdk/Sdk/Sdk.props (top)
  +-- Stride.Frameworks.props       (framework constants)
  +-- Stride.Platform.props         (StrideHostPlatform, output paths)
  +-- Stride.Graphics.props         (default graphics APIs)
  +-- Stride.NativeBuildMode.props   (Clang/MSVC)
  +-- Microsoft.NET.Sdk/Sdk.props   (base .NET SDK)
  +-- Sdk.props (bottom)             (AllowUnsafeBlocks, etc.)
      |
YourProject.csproj
      |
Stride.Build.Sdk/Sdk/Sdk.targets (top)
  +-- Microsoft.NET.Sdk/Sdk.targets (base .NET SDK)
  +-- Stride.Platform.targets       (platform defines, mobile properties)
  +-- Stride.Frameworks.targets     (per-TFM StrideTargetFramework; StridePlatform from Stride.Core.Platform.targets)
  +-- Stride.Graphics.targets       (API defines, UI framework)
  +-- Stride.GraphicsApi.InnerBuild.targets (multi-API dispatch)
  +-- Stride.Dependencies.targets   (native libraries)
  +-- Stride.AssemblyProcessor.targets
  +-- Stride.CodeAnalysis.targets
  +-- Stride.PackageInfo.targets
  +-- Sdk.targets (bottom)           (shader codegen, auto-pack, etc.)
```

---

## Property Reference

### Platform

| Property | Purpose | Set by |
|----------|---------|--------|
| `StridePlatform` | Platform the project builds for (Windows, Linux, macOS, Android, iOS, UWP); empty for a portable build. In order: the OS the framework names (`net10.0-windows`, `-android`, `-ios`, `-macos`), else the value the project sets, else the OS of `RuntimeIdentifier` (`win-*`, `linux-*`, `osx-*`). Only known after the project body: don't read it in props files or in a csproj body | `Stride.Core.Platform.targets` (in the Stride.Core package; the SDK imports it from the checkout) |
| `StridePlatformPortable` | `true` when the build names no platform (`net10.0` with no `StridePlatform` and no `RuntimeIdentifier`): it runs on every desktop OS, with Vulkan and the native libraries of each. A portable executable must set `StrideGraphicsApi` to `Vulkan`, else its build fails (`Stride.Graphics.targets`) | `Stride.Core.Platform.targets` |
| `StridePlatformFullName` | Platform name + optional `StrideBuildDirExtension` suffix | Stride.Platform.props |
| `StridePlatforms` | Semicolon-separated list of target platforms | `StrideHostPlatform` when not set |
| `StrideHostPlatform` | Desktop platform of the build machine (Windows, macOS, Linux), for what runs there: the asset compiler, tests, `build/Stride.Local.props` | Stride.Platform.props, before `build/Stride.Local.props`; `Stride.Core.Platform.targets` for package consumers |
| `StridePlatformDeps` | Platform identifier for native deps (dotnet, Android, iOS) | Stride.Platform.props |

**Platform defines** (added to `DefineConstants`):

| Platform | Defines |
|----------|---------|
| Windows/Linux/macOS | `STRIDE_PLATFORM_DESKTOP` |
| Android | `STRIDE_PLATFORM_MONO_MOBILE;STRIDE_PLATFORM_ANDROID` |
| iOS | `STRIDE_PLATFORM_MONO_MOBILE;STRIDE_PLATFORM_IOS` |
| All .NET | `STRIDE_RUNTIME_CORECLR` |

**Minimum OS versions of the mobile platforms** (`SupportedOSPlatformVersion`, set in Stride.Platform.targets):

| Platform | Minimum | Why |
|----------|---------|-----|
| Android | API 33 | The Vulkan backend requires Vulkan 1.3, which the system Vulkan loader exposes only from Android 13 (API 33). Stride.Native is built for API 33 (`Stride.Native.targets`). The manifest of Stride.Graphics (`Platforms/Android/AndroidManifest.xml`), which the Android build merges into the game's, holds both: `minSdkVersion` 33, so a game with a lower minimum fails to build, and `android.hardware.vulkan.version` `0x403000`, so Google Play hides the game on devices whose driver has an older Vulkan. |
| iOS | 18.0 | MoltenVK and Stride.Native are built for iOS 18.0 (`dep-moltenvk.xcconfig`, `Stride.Native.targets`). The iOS template also requires an A12 GPU (`iphone-ipad-minimum-performance-a12` in its Info.plist), for the iPads that iPadOS 18 still runs on. |

### Graphics API

| Property | Purpose | Set by |
|----------|---------|--------|
| `StrideGraphicsApi` | Current API (Direct3D11, Direct3D12, Vulkan, Null): the per-API inner build's, else `StrideDefaultGraphicsApi` | Stride.Graphics.props, corrected in Stride.GraphicsApis.targets |
| `StrideGraphicsApis` | The APIs to build on the desktop frameworks (`net10.0`, `net10.0-windows`), semicolon-separated, or `All` (Direct3D11, Direct3D12, Vulkan: what the packages hold). The SDK only reads it; a name Stride doesn't build is a build error | `build/Stride.Local.props` / environment / command line |
| `StrideDefaultGraphicsApi` | The API of an evaluation that isn't dispatched per API: the first API of `StrideGraphicsApis` that its framework builds | Stride.GraphicsApis.targets |
| `StrideGraphicsApiDependent` | Enable multi-API inner builds | Project (.csproj) |
| `StrideTestGraphicsApis` | APIs the test projects build, among those of `StrideGraphicsApis` | `build/Stride.Local.props` / command line |
| `StrideTestDefaultGraphicsApi` | API a Windows game test runs on when `STRIDE_GRAPHICS_API` doesn't name one, one of the APIs it builds | `build/Stride.Local.props` |

**APIs each framework builds** (Stride.GraphicsApis.targets): each evaluation builds the APIs of `StrideGraphicsApis` that its framework can build, the same whether the list comes from `build/Stride.Local.props`, an environment variable or `-p:`. A framework of one API always builds it, so one list serves a build that also has Android. A list a framework can meet only in part builds what it can; one it can't meet at all (`Direct3D12` on Linux) is a build error.

| Framework | Can build | Default (empty list) | `All` |
|-----------|-----------|----------------------|-------|
| `net10.0`, `net10.0-windows`, built on and for Windows | Direct3D11, Direct3D12, Vulkan, Null | Direct3D11 | Direct3D11, Direct3D12, Vulkan |
| `net10.0` built on Linux or macOS, or for Linux or macOS (a `linux-*`/`osx-*` RID) | Vulkan, Null | Vulkan | Vulkan |
| Android, iOS, `net10.0-macos` | Vulkan | Vulkan | Vulkan |
| UWP | Direct3D11 | Direct3D11 | Direct3D11 |

Null is built only when the list names it.

**Graphics API defines** (added to `DefineConstants`):

| API | Defines |
|-----|---------|
| Direct3D11 | `STRIDE_GRAPHICS_API_DIRECT3D;STRIDE_GRAPHICS_API_DIRECT3D11` |
| Direct3D12 | `STRIDE_GRAPHICS_API_DIRECT3D;STRIDE_GRAPHICS_API_DIRECT3D12` |
| Vulkan | `STRIDE_GRAPHICS_API_VULKAN` |

### Build Control

| Property | Purpose | Set by |
|----------|---------|--------|
| `StrideRuntimeTargetFrameworks` | SDK-computed runtime TFM set; a runtime project sets `<TargetFrameworks>` to this (or the `…Windows`/`…MacOS` variant) | SDK (Stride.Platform.props) |
| `StrideAssemblyProcessor` | Enable IL post-processing (serialization, module init) | Project (.csproj) |
| `StrideAssemblyProcessorOptions` | Processor flags (e.g., `--serialization --auto-module-initializer`) | Project (.csproj) |
| `StrideCodeAnalysis` | Enable code analysis rules | Project (.csproj) |
| `StrideCompileAssets` | Enable asset compilation | Project (.csproj) |
| `StrideScript` | Project is a script assembly (auto-enables StrideAssemblyProcessor) | Project (.csproj) |
| `StridePublicApi` | Generate .usrdoc documentation files | Project (.csproj) |
| `StridePackageBuild` | Building for NuGet release | Build script |
| `StrideSkipUnitTests` | Skip test projects (faster builds) | Command line |
| `StrideLocalized` | Project has localization satellite assemblies | Project (.csproj) |

### Frameworks

| Property | Value | Purpose |
|----------|-------|---------|
| `StrideFramework` | `net10.0` | Base target framework |
| `StrideFrameworkWindows` | `net10.0-windows` | Windows-specific TFM |
| `StrideFrameworkAndroid` | `net10.0-android` | Android TFM |
| `StrideFrameworkiOS` | `net10.0-ios` | iOS TFM |
| `StrideEditorTargetFramework` | `net10.0-windows` | Editor TFM (WPF) |
| `StrideXplatEditorTargetFramework` | `net10.0` | Cross-platform editor TFM |

### UI Framework

| Property | Purpose |
|----------|---------|
| `StrideUI` | Semicolon-separated UI frameworks: SDL, WINFORMS, WPF |
| `StrideUIList` | Item group generated from `$(StrideUI)` |

SDL is included for all non-UWP platforms. WINFORMS and WPF are added on Windows when using Direct3D11, Direct3D12, or Vulkan.

Defines: `STRIDE_UI_SDL`, `STRIDE_UI_WINFORMS`, `STRIDE_UI_WPF`.

---

## Graphics API Multi-Targeting

Projects with `StrideGraphicsApiDependent=true` build separate binaries per API:

```
bin/Release/net10.0/
    Direct3D11/Stride.Graphics.dll
    Direct3D12/Stride.Graphics.dll
    Vulkan/Stride.Graphics.dll
```

This is implemented via a custom inner build system (`Stride.GraphicsApi.InnerBuild.targets`) that:
1. Dispatches separate MSBuild inner builds per API, each with `StrideGraphicsApi` set
2. Adjusts output paths to include the API name
3. Propagates `StrideGraphicsApiDependent` through ProjectReference chains
4. Creates the correct NuGet package layout with API-specific subdirectories

One task, `StrideSelectGraphicsApiFiles` (called from `Stride.GraphicsApiSpecificPackages.targets`, shipped in the `Stride.Graphics` package), chooses the files of the APIs an output holds, from packages and from project references alike:

- An output for one API (a game, a per-API test) gets them flat. A multi-API host (Game Studio, the asset compiler, the Windows game tests, `StrideMultiGraphicsApiHost`) gets each API's files in its `<Api>/` subfolder.
- A package assembly built per API comes from the `lib/<tfm>/<Api>/` folder of the package.
- An API-specific package (`StrideGraphicsApiSpecificPackage`, such as `Silk.NET.Direct3D12`, `Vortice.Vulkan` or `Stride.Dependencies.SpirvToDxil`) is dropped when the output holds none of its APIs, unless the project asks for it with its own `PackageReference`. A multi-API host keeps the natives of every such package, in its root.
- A native that a Stride library ships for every API but only some APIs load (`StrideGraphicsApiSpecificNative`, by file name: `WinPixEventRuntime` for Direct3D12, the VR loaders `openvr_api` for Direct3D11 and `openxr_loader` for Direct3D11, Direct3D12 and Vulkan) is left out of the outputs for one other API, from packages and project references alike. A multi-API host keeps it, in its root.

**Note:** This is non-standard MSBuild. IDEs may default IntelliSense to the first API.

---

## Assembly Processor

When `StrideAssemblyProcessor=true`, the SDK runs IL post-processing after compilation:

- **Serialization code generation** — generates binary serializers for `[DataContract]` types
- **Parameter key generation** — for shader parameter keys
- **Auto module initializer** — registers assemblies at startup

The processor is copied to a temp directory (keyed by hash) to avoid file locking during parallel builds.

Common option combinations:

| Project type | Options |
|-------------|---------|
| Engine library | `--parameter-key --auto-module-initializer --serialization` |
| Core library | `--auto-module-initializer --serialization` |

---

## Build Tasks

The MSBuild tasks of Stride's targets (the SDK, and the `build/` files of the packages) are classes of one assembly, [Stride.Build.Tasks](../../sources/sdk/Stride.Build.Tasks). Every `UsingTask` loads it from `$(StrideBuildTasksAssembly)`, which [Stride.BuildTasks.targets](../../sources/core/Stride.Core/build/Stride.BuildTasks.targets) sets:

- **In a checkout** (the engine build, and a game on the dev packages), from the DLL committed in `deps/Stride.Build.Tasks`, through a copy in `%TEMP%\stride\BuildTasks\<hash>\`. The copy runs once per change of the DLL, in a task host that exits afterwards, so no MSBuild node or Visual Studio keeps the committed file locked.
- **In a game that uses the packages**, from `tools/BuildTasks/` of the `Stride.Core` package.

Don't write inline tasks (`RoslynCodeTaskFactory`): MSBuild compiles one again in each node that uses it, 0.5 to 1.4 s each time. CI fails on one.

To add or change a task:

1. Add or change its class in `sources/sdk/Stride.Build.Tasks`, and declare it with `<UsingTask TaskName="..." AssemblyFile="$(StrideBuildTasksAssembly)" />`.
2. Raise the `Version` of `Stride.Build.Tasks.csproj`. Visual Studio's MSBuild loads an assembly once per name and version, so with the same version it would keep running the old tasks after a checkout.
3. Build it in Release: `dotnet build sources/sdk/Stride.Build.Tasks -c Release`. This writes `deps/Stride.Build.Tasks/Stride.Build.Tasks.dll` and its `.hash`. Commit both with the source.

CI builds the DLL again and fails when its bytes differ from the committed ones, or when the DLL changed and the version didn't. The build is reproducible (pinned compiler, path map, no PDB), but with another .NET SDK you may get other bytes: then take the DLL that the failed CI job uploads.

---

## Native Build Mode (Clang / MSVC)

Native C++ projects (`.vcxproj` under `sources/native/`) are built using one of two toolchains, selected by `Stride.NativeBuildMode.props`:

| Mode | Compiler | Linker | Output |
|------|----------|--------|--------|
| **MSVC** | clang | MSVC `link.exe` | Windows PE |
| **Clang** | clang | LLVM LLD | PE / ELF / Mach-O (cross-platform) |

Auto-selection rules (in order):

1. Explicit override via `-p:StrideNativeBuildMode=Clang|MSVC`, env var, or property → wins.
2. Cross-compile (`StridePlatform` set to anything but `Windows`; a portable build, with none, is not one) → **Clang** (MSVC linker can't produce ELF/Mach-O).
3. `VCINSTALLDIR` set (VS Developer Command Prompt) **AND** `MSBuildRuntimeType == Full` (running under `MSBuild.exe`, not `dotnet build`) → **MSVC**.
4. Everything else → **Clang**.

The `MSBuildRuntimeType == Full` requirement is load-bearing: the .NET Core MSBuild engine used by `dotnet build` and `dotnet msbuild` cannot build `.vcxproj` end-to-end (it loads the Cpp targets but fails at task execution because `Microsoft.Build.CPPTasks.Common` depends on the Framework-only `Microsoft.Build.Utilities.Core`). Without this gate, `dotnet build` from a Developer Command Prompt would pick MSVC and fail with `MSB4278` / `TypeLoadException`. Refs: [dotnet/msbuild#6482](https://github.com/dotnet/msbuild/issues/6482), [dotnet/sdk#10239](https://github.com/dotnet/sdk/issues/10239).

Practical effect:

| Shell | Tool | Mode |
|-------|------|------|
| Regular shell on Windows | `dotnet build` | Clang |
| VS Developer Command Prompt | `MSBuild.exe` | MSVC |
| VS Developer Command Prompt | `dotnet build` / `dotnet msbuild` | Clang |
| VS IDE | (msbuild.exe) | MSVC |
| Linux/macOS | `dotnet build` | Clang |

---

## Native Libraries

A project lists the native libraries it ships as `StrideNativeLib` items, with `Link` set to their path in the output: `runtimes/<rid>/native/<file>`, or another path for a file loaded next to the assembly. A library built per graphics API declares the natives of every API in each variant, as its package has one `runtimes/` folder for all of them: a game gets the same natives from project references and from packages. `Stride.Dependencies.targets` gives them to the builds that need them, pointing at the declared file (in `deps/`, a package, or the output of `Stride.Native.targets`):

- The project copies them to its own output, for the OSes of its target framework (a `net10.0` library: the desktop OSes in `StridePlatforms`). A dev-redirect package serves them from there.
- Nothing reaches the referencing projects through the build. The public target `StrideGetNativeLibraries` returns the natives of a project and of its references, with their runtime identifier (`StrideNativeRuntime`).
- An executable calls it and copies the natives to its output with a target. They are not `None` items, which would also reach every project that references the executable. The up-to-date check of Visual Studio compares each copy with its source (`UpToDateCheckBuilt` with `Original`), as for the natives a library copies to its own output. The layout is that of the .NET SDK for NuGet natives: with a `RuntimeIdentifier`, the natives of that RID (else of the RID it falls back to) flat in the output; without one, those of the OSes it runs on under `runtimes/<rid>/native/`. An iOS app links the `.a` files as `NativeReference` items instead.
- Android: `AndroidNativeLibrary` items with their `Abi`. The Android SDK packs them in the library's `.aar`, and the app puts them in its APK.
- The package gets every native under `runtimes/<rid>/native/`. A library built per graphics API packs those of its default API's variant only.
- The D3D12 Agility SDK is not a `StrideNativeLib`: `_StrideAddD3D12AgilitySDK` (`Stride.GraphicsApiSpecificPackages.targets`, for packages and project references alike) copies the files of the `Microsoft.Direct3D.D3D12` version restore resolved for the build's framework and runtime identifier (read from the restore graph of `project.assets.json` by `StrideGetResolvedPackageVersion`) into `D3D12/` of a build for Direct3D12, or `Direct3D12/D3D12/` of a multi-API host.

---

## Development Workflow

SDK files are imported from source, so an edit takes effect on the next build: there is nothing to rebuild or clear first.

### Testing Changes

```bash
# Test a single project
dotnet build sources\core\Stride.Core\Stride.Core.csproj

# Test with restore (catches restore-phase issues)
dotnet msbuild -restore -t:Build sources\core\Stride.Core\Stride.Core.csproj
```

### Debugging MSBuild Evaluation

Preprocess a project to see the fully expanded MSBuild XML:

```bash
dotnet msbuild -preprocess:output.xml sources\core\Stride.Core\Stride.Core.csproj
dotnet msbuild -property:TargetFramework=net10.0 -preprocess:output.xml sources\core\Stride.Core\Stride.Core.csproj
```

Verbose build output:

```bash
dotnet build -v:detailed sources\core\Stride.Core\Stride.Core.csproj
```

---

## Design Decisions

### SDK composition: internal chaining

`Stride.Build.Sdk` internally imports `Microsoft.NET.Sdk`. A project only imports the `Sdk.props`/`Sdk.targets` of one Stride SDK. This follows the pattern used by `Microsoft.NET.Sdk.Web` and gives the SDK full control over import order.

The alternative (importing `Microsoft.NET.Sdk` in each project, then the Stride SDK on top) was rejected: more verbose, potential ordering issues, and two imports to manage per project.

### Three SDKs instead of one

Separating `Stride.Build.Sdk.Editor` prevents engine runtime projects from accidentally depending on editor frameworks (WPF). Separating `Stride.Build.Sdk.Tests` keeps xunit dependencies out of production code. The hierarchy ensures each project type gets exactly the right defaults.

### No `Stride.Build.Sdk.Runtime`

Initially considered, but unnecessary. Runtime projects use `Stride.Build.Sdk` directly and declare `<TargetFrameworks>$(StrideRuntimeTargetFrameworks)</TargetFrameworks>` — a set the SDK precomputes in `Stride.Platform.props` from the active platforms.

### Evaluation timing: defaults in props, logic in targets

All user-configurable flags (`StrideAssemblyProcessor`, `StrideCodeAnalysis`, etc.) get default values in `Sdk.props` and are checked in `Sdk.targets`. This is the standard MSBuild SDK pattern. (Framework selection sidesteps it differently — see the note under [Correct patterns](#correct-patterns).)

---

## Troubleshooting

### Properties from .csproj not visible

The property is likely being read in `Sdk.props` (too early). Move the logic to `Sdk.targets`.

### Multi-targeting not working

Ensure the .csproj declares `<TargetFrameworks>$(StrideRuntimeTargetFrameworks)</TargetFrameworks>` (or the `…Windows`/`…MacOS` variant; tests use `$(StrideTestTargetFrameworks)`). The set is computed in `Stride.Platform.props` from `$(StridePlatforms)`, so pass `-p:StridePlatforms=Windows;Android` (etc.) to target other platforms.

### Assembly processor not running

Check that `StrideAssemblyProcessor=true` is set. Verify the processor binaries exist in `deps/AssemblyProcessor/`.

---

## References

- [MSBuild SDKs Documentation](https://learn.microsoft.com/visualstudio/msbuild/how-to-use-project-sdk)
- [.NET SDK Source](https://github.com/dotnet/sdk)
- [Microsoft.Build.* SDKs](https://github.com/microsoft/MSBuildSdks) — examples of custom SDKs
