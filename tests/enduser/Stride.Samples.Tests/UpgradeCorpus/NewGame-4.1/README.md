# NewGame-4.1

The New Game of Game Studio 4.1.0.1948, as it wrote it, for the upgrade tests. Do not change these files: the test copies them and upgrades the copy.

- Made on 2026-11-28 by the `NewGameTemplateGenerator` of the `Stride.Assets.Presentation` 4.1.0.1948 package, run without its window, with the window's default settings: name `MyGame`, platforms Windows, Android and iOS, Direct3D 10 profile, HDR, no asset pack.
- The generator ran on .NET SDK 6.0.428 with the `android` and `ios` workloads, and took every package from nuget.org. Its build output (`bin`, `obj`) is left out.
- `MyGame.sln` has an empty `Global` section, as Game Studio 4.1 wrote it: no build configuration.
- The library targets `net6.0-windows;net6.0-android;net6.0-ios`, and each executable its platform's framework.
