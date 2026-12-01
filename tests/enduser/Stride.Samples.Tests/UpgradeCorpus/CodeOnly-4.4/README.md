# CodeOnly-4.4

A code-only game of Stride 4.4.3, for the upgrade tests: one console project that is its own executable, with no solution, no `.sdpkg` and no assets. It names no platform: `net10.0`, with no runtime and no `StridePlatform`, which 4.4 built for the machine that builds and 4.5 refuses without `StrideGraphicsApi` set to Vulkan (step `Stride-4.5.8-P1`). Do not change these files: the test copies them and upgrades the copy.

- Made on 2026-12-01 with the steps of the page [Create Project - Engine Only](https://stride3d.github.io/stride-community-toolkit/manual/code-only/create-project-engine-only.html) of the Stride Community Toolkit (commit `611c8f2e8a`): `dotnet new console --framework net10.0 --name CodeOnlyGame`, `dotnet add package Stride.Engine` and `dotnet add package Stride.AssetCompiler` at 4.4.3, then `IncludeAssets="build;buildTransitive"` on the asset compiler, as the page says.
- `Program.cs` is the toolkit's `E01_3D_BasicScene_EngineOnly` example at that commit, under the toolkit's MIT license.
- Made on .NET SDK 10.0.404, with every package from nuget.org. It builds; its build output (`bin`, `obj`) is left out.
