# NewGame-4.4

The New Game of the Stride 4.4.3 templates, as they wrote it, for the upgrade tests. Do not change these files: the test copies them and upgrades the copy.

- Made on 2026-11-29 by `dotnet new stride-game -n MyGame -p windows -p linux -p macos` of the `Stride.Templates.Games` 4.4.3 package, with the template's defaults otherwise: HDR, Direct3D 10 profile. It ran on .NET SDK 10.0.404, in its own template hive, and took every package from nuget.org.
- Game Studio 4.4 runs the same template for its New Game, but writes the solution itself. This is the solution of the template: `MyGame.slnx`.
- Every project already targets `net10.0`, the Windows executable `net10.0-windows`. The Linux and macOS executables have no runtime identifier.
- The `.gitignore` is the template's.
