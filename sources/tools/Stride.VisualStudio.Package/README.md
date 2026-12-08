# Stride.VisualStudio.Package

The Stride extension for Visual Studio: an out-of-process VisualStudio.Extensibility extension (.NET 10, Visual
Studio 2026 18.11 and later). Its shader highlighting is the separate [Stride.VisualStudio.Package.Shaders](../Stride.VisualStudio.Package.Shaders/README.md).

## Debugging (F5)

Open `sources/tools/Stride.VisualStudio.slnx` and press F5: Visual Studio builds the extension and starts its
experimental instance with it. It needs the **Visual Studio extension development** workload.

The released extension installs for all users, and every instance of Visual Studio loads it, the experimental one
too. A Debug build has its own Id, `Stride.VisualStudio.Package.Dev`, shown as **Stride (Dev)**, so it loads next to
the released one instead of being hidden by it. Both then register the same commands, so each shows twice.
Disabling the released one in the experimental instance doesn't last after a restart: uninstall it from your main
Visual Studio while you work on the extension.
