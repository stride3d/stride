# NewGame-4.3

The New Game of Game Studio 4.3.0.2507, as it wrote it, for the upgrade tests. Do not change these files: the test copies them and upgrades the copy.

- Made on 2026-11-29 by the `NewGameTemplateGenerator` of the `Stride.Assets.Presentation` 4.3.0.2507 package, run without its window, with the window's default settings: name `MyGame`, platforms Windows, Linux and macOS, Direct3D 10 profile, HDR, no asset pack.
- The generator ran on .NET SDK 10.0.404, and took every package from nuget.org. Its build output (`bin`, `obj`) is left out.
- `MyGame.sln` has an empty `Global` section, as Game Studio 4.3 wrote it: no build configuration.
- The library targets `net10.0-windows;net10.0`. The executables have the runtime identifiers `win-x64`, `linux-x64` and `osx-x64`.
- The `.gitignore` is Game Studio's. It ignores `*.manifest`, so `MyGame.Windows/app.manifest` is added to git by force.
