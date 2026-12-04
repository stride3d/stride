# Cross-platform notes

The launcher is an Avalonia 12 application for `net10.0`, the same [.NET tool](packaging.md#the-net-tool) on every OS, with a package per RID: `win-x64`, `win-arm64`, `linux-x64` and `osx-arm64`. This file lists the code paths that behave differently per OS and what the remaining gaps are.

## Executable shape

| Platform | Game Studio file | How it is started |
|---|---|---|
| Windows | `Stride.GameStudio.Avalonia.Desktop.exe` (with fallback to `Stride.GameStudio.exe`) | `Process.Start(exe, args)` |
| Linux | `Stride.GameStudio.Avalonia.Desktop.dll` | `Process.Start("dotnet", $"{dll} {args}")` |

The choice is in `StrideVersionViewModel.UpdateAvailableEditors` and `DotNetHostSelector.NativeStartInfo`, which invokes `dotnet` when there is no apphost next to the dll.

### Windows on Arm

The launcher runs as `win-arm64` there, but Game Studio is built for `win-x64` only: it runs under emulation, on the x64 .NET, which Windows puts in `Program Files\dotnet\x64`. The prerequisites of a Stride version look for any .NET SDK of their major in `Program Files\dotnet`, so they don't install the x64 one when the arm64 SDK is there. Before it starts an editor of another processor than its own, [EditorDotNet.cs](../../sources/launcher/Stride.Launcher/Services/EditorDotNet.cs) looks for a .NET of that processor with the editor's frameworks and SDK, and offers to install the SDK when there is none. The tool gets only `DOTNET_ROOT_ARM64` (see [menu entries](#menu-entries)): Game Studio inherits it, and an x64 apphost ignores it, while it would load the arm64 .NET from `DOTNET_ROOT`.

## Windows-only code paths

Searching for `OperatingSystem.IsWindows()` in the launcher shows the remaining divergences.

### Prerequisites installer

`StrideStoreVersionViewModel.RunPrerequisitesInstaller` runs `{InstallPath}/Bin/Prerequisites/install-prerequisites.exe`. That binary is a Windows installer — it is simply skipped on non-Windows since the DirectX / .NET prerequisites it ships don't apply.

### Visual Studio integration

`VsixVersionViewModel` relies on `Stride.Core.CodeEditorSupport.VisualStudio.VisualStudioVersions` to find installed VS instances. This uses `vswhere` internally and returns nothing on Linux/macOS, so the VSIX entries are effectively hidden. The code does not branch explicitly — it just finds no targets and the command stays disabled.

### Installers

The setup ([Setup/](../../sources/launcher/Setup/), Advanced Installer) and its bootstrapper are Windows only. On Linux and macOS the user installs the tool with `dotnet tool install -g Stride.Launcher` (or `stride launcher`, which does it), and the launcher writes its [menu entry](#menu-entries) at its first start. See [packaging.md](packaging.md).

## Menu entries

On Windows the setup makes the Start Menu entry. On Linux, [DesktopEntry.cs](../../sources/launcher/Stride.Launcher/Services/DesktopEntry.cs) writes one at each start of the tool, when it changed, and on macOS [LauncherBundle.cs](../../sources/launcher/Stride.Launcher/Services/LauncherBundle.cs) writes an application bundle with [MacAppBundle.cs](../../sources/shared/MacAppBundle.cs), shared with Game Studio. The Linux entry starts the tool's command with `DOTNET_ROOT_<ARCH>` of the .NET the launcher runs on, since an apphost doesn't look at the `PATH`: a .NET only in `~/.dotnet` is found that way. The bootstrapper, `stride launcher` and the update script set the same variable, and never `DOTNET_ROOT`, which apphosts of every processor read.

- **Linux:** `stride-launcher.desktop` in `$XDG_DATA_HOME/applications` (`~/.local/share/applications`), and a 256 px PNG of the icon in `icons/hicolor/256x256/apps`. `StartupWMClass=Stride.Launcher`, the X11 window class that Avalonia gives the windows (the name of the entry assembly), lets GNOME show the windows under the entry's icon. `TryExec` names the command, so menus hide the entry once the command is gone: `dotnet tool uninstall` runs no code of the tool that could remove the entry. The two files stay.
- **macOS:** `~/Applications/Stride Launcher.app`, whose executable is the native stub of the osx-arm64 tool package ([stride-app-stub.c](../../sources/launcher/MacAppStub/stride-app-stub.c)). The stub starts the global tool `stride-launcher` as its child, with `DOTNET_ROOT` set to the .NET with the newest runtime: the bundle is then the application that the Dock shows, and that macOS asks the Documents permission for, with the text of `NSDocumentsFolderUsageDescription`. Started from Terminal or by `stride launcher`, the launcher writes the bundle when needed, and starts again in it with `open -n`. The bundle is signed ad hoc on the machine, and macOS keeps the user's answer while its contents stay the same: so it is written only when it is missing or older than the version that `LauncherBundle` gives it, never at an update of the tool. The launcher's `/Uninstall` deletes the bundle, unless the user cancels it. A plain `dotnet tool uninstall` runs no code of the tool, so the entry stays in Launchpad until the user starts it once more: the stub then finds the tool gone, removes the bundle and says so in an alert.

### Game Studio's bundle on macOS

Game Studio runs in a bundle of its own, `~/Applications/Stride Game Studio.app`, with the same stub and Game Studio's icon: the Dock then shows Game Studio by its name, and macOS asks the Documents permission in its name. A Game Studio started by the launcher process itself would share the launcher's bundle, and the Dock would show it as `dotnet`; started from Terminal, it would run under Terminal's permission.

- **Who writes it:** Game Studio, at its start ([GameStudioBundle.cs](../../sources/editor/Stride.GameStudio.Avalonia.Desktop/GameStudioBundle.cs)), when the bundle is missing or older than `MacAppBundle.GameStudio`, with the stub that its package carries. A lock beside the bundle lets one Game Studio write it while the others wait. The launcher and the CLI never write it.
- **How it starts:** the start line, with its working folder and its whole environment, goes in a request: a property list in `stride/gamestudio-start` of the per-user temporary folder ([MacBundleStart.cs](../../sources/shared/MacBundleStart.cs), shared by the launcher, the CLI and Game Studio). The bundle is opened with `open -n` and the name of the request. The stub reads the request, deletes it, starts the program as its child with `STRIDE_GAMESTUDIO_BUNDLE` set to the bundle's path, and waits for it. Any program can open the bundle with arguments, so they name a request, never a program, and a request older than a minute is not run. Keys are only added to the request: a stub ignores those it doesn't know, and takes a default for those that are missing.
- **Who starts it:** the launcher and `stride studio` start Game Studio through the bundle when it is there, and start it themselves when it isn't or `open` fails. A Game Studio started outside the bundle, as by them the first time or by `dotnet …dll`, writes the bundle and starts again in it before Avalonia starts. It runs where it is started under a debugger, from a build folder rather than a package, or with `STRIDE_NO_APP_BUNDLE` set, as from a terminal whose output it should keep.
- **Inside the bundle:** Game Studio starts its next process, such as a restart on another project, through the bundle too: a process that it started itself would run on after the bundle closed, and the Dock would show it as `dotnet`. It also brings an older bundle up to date, and starts again in the new one only when the old stub doesn't read its requests (`MacBundleStart.MinimumGameStudioVersion`).
- **Opened on its own,** from the Dock or Spotlight, the bundle opens the launcher's bundle, or says how to open a project when there is none.

Inside a bundle of the same name, `Application.Name` leaves `dotnet` in the menu bar, so Game Studio also sets the `CFBundleName` that AppKit reads, before Avalonia starts ([MacApplicationName.cs](../../sources/presentation/Stride.Core.Presentation.Avalonia/Windows/MacApplicationName.cs)).

## Telemetry and privacy policy

Both `Stride.Metrics` / `MetricsClient` (telemetry) and `PrivacyPolicyHelper` (first-run consent prompt, uninstall-time revoke) have been **intentionally and permanently removed** from the launcher. They will not be ported. No cleanup of legacy privacy-policy state is performed on uninstall — telemetry was removed, so any residual registry keys or settings files from the old WPF launcher are harmless orphans and do not need to be scrubbed.

## Launcher ↔ GameStudio IPC

When `AutoCloseLauncher` is on, the launcher passes IPC information to Game Studio via a CLI argument so Game Studio can signal back once it has started.

| Platform | Argument | Mechanism |
|---|---|---|
| Windows | `/LauncherWindowHandle <hwnd>` | Game Studio sends a Win32 `WM_CLOSE` message to the launcher's HWND. `MainWindow.OnOpened` captures the HWND via `TryGetPlatformHandle()`. |
| Linux (and other non-Windows) | `/LauncherPipe <pipeName>` | The launcher starts a `NamedPipeServerStream` and waits for a connection (up to 2 minutes). Game Studio connects via `NamedPipeClientStream` once its main window is loaded and writes one byte. The launcher raises `CloseRequested` and the window closes gracefully. |

Both paths are implemented:
- **Launcher side:** `MainViewModel.StartStudio` — branches on `OperatingSystem.IsWindows()`. Non-Windows path starts `WaitForGameStudioPipeSignalAsync` and injects `/LauncherPipe <name>`. `MainWindow.axaml.cs` wires `CloseRequested → OnClosingAsync`.
- **Game Studio side:** `Program.ParseLauncherArgs` (in `Stride.GameStudio.Avalonia.Desktop`) parses both argument styles and sets `App.LauncherNotifier`. `MainWindow.OnLoaded` fires it once.

## Settings paths

All config paths go through `EditorPath` (linked file from `Stride.Core.Assets.Editor.Wpf`). `EditorPath.UserDataPath` resolves to:

- `%LocalAppData%\Stride\` on Windows
- `$XDG_DATA_HOME/Stride/` (or `~/.local/share/Stride/`) on Linux
- `~/Library/Application Support/Stride/` on macOS

The launcher writes `LauncherSettings.conf` and the `launcher.lock` single-instance marker under these paths. No OS-specific branching is needed.

## Icons

Window icons (`Launcher.ico`) are served through Avalonia's resource system. The `.ico` format is used on every platform; Avalonia picks the best-matching size at runtime.

## Recent-project "Show in Explorer"

`RecentProjectViewModel.Explore` reveals the selected recent project in the platform's native file manager:

- **Windows:** `explorer.exe /select,{path}` (unchanged from master).
- **macOS:** `open -R {path}` — reveals the file in Finder.
- **Linux:** `dbus-send` invocation of `org.freedesktop.FileManager1.ShowItems` on the session bus (implemented by GNOME Nautilus, KDE Dolphin, Cinnamon Nemo, XFCE Thunar, LXDE PCManFM, and others). Falls back to `xdg-open {parent-dir}` when the DBus call fails — e.g. on minimal WMs without an `org.freedesktop.FileManager1` implementer, or headless environments without a session bus.

All failures are swallowed silently (no dialog, no crash) since they are not actionable from inside the launcher.

## Testing surface

When exercising changes, run the launcher on both Windows and Linux, and on macOS for the menu entry, the Dock and the update script. The update script differs per OS (see [self-update.md](self-update.md#the-update-script)). Known gaps that will not reproduce on Linux:

- The bootstrapper and its setup, which the tool runs on Windows.
- First-install VSIX prompt (no VS instances).
- Prerequisites installer on first run.

Conversely, on Windows the `dotnet` launch path (the `.dll` branch in `StartStudio`) is unreachable unless a Linux-built package is opened.
