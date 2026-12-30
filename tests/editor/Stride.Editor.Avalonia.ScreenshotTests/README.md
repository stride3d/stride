# Avalonia Game Studio screenshot tests

Each test runs one or more scenarios of [Scenarios.cs](Scenarios.cs), each in a Game Studio of its own, and compares pictures of it with `baselines/<first scenario>/<picture>.png`. Game Studio runs headless: it draws in memory, without a window system, so the tests also run with a locked screen.

Only `RealWindow` opens Game Studio on the desktop, as users see it. On Windows, it also checks that the scene goes to the window through the GPU; Lavapipe on Linux can't do that. The test needs a screen larger than 1920x1080. To leave it out, add `--filter "DisplayName!~RealWindow"`.

`RunGame` starts the game that `EditScene` made, which also opens a window. The game takes a picture of itself with `Stride.Games.AutoTesting` ([Game](Game) is compiled into it), then exits.

```
dotnet test tests/editor/Stride.Editor.Avalonia.ScreenshotTests
```

The pictures and the games of the last run are in `bin/editor-tests/avalonia/<first scenario>/`. Linux needs a Vulkan driver and a display server (`Xvfb` is enough), as the game tests do. Game Studio turns on the debug layer of the graphics API where the machine has it; its messages are in the output of the test.

## Graphics API

On Windows, Game Studio renders with Direct3D 11. To run the tests on another API that `StrideGraphicsApis` lists (`build/Stride.Local.props`), add `-e STRIDE_GRAPHICS_API=Direct3D12` (or `Vulkan`). Leave `RealWindow` out then: Avalonia only shares the frames of Direct3D 11 on Windows.

## Baselines

There is one set for every system and graphics API, taken on Windows with Direct3D 11. The code editor draws with Liberation Mono there, not with the code font of the system. The comparison ([Picture.cs](../../infra/Shared/Picture.cs)) accepts the differences in text smoothing between systems, and also a short label that moves by one pixel. It does not accept a missing icon, or one that lost its color.

When a change of the editor changes pictures on purpose, take the new ones from the CI run, by its number or its address:

```
dotnet run --file tests/editor/update-baselines.cs -- <run>
```

This replaces only the baselines that didn't match on Windows with Direct3D 11, and adds the missing ones. The WPF Game Studio tests use the same script: it takes what the run has of both. It needs the [GitHub CLI](https://cli.github.com). Without a run, it takes the pictures of the last local runs: do this only on Windows with Direct3D 11.

Look at each changed picture (`git diff --stat` lists them), then put it in the commit that changed it. Delete the baseline of a picture that no scenario takes any more: the test names it.

## New scenario

Add it to `Scenarios.All`, and its name to `EditorScreenshotTests`. The first run fails because it has no baseline, and says where the picture is.

- Take a picture of the panel that the scenario is about, not of the window: a change elsewhere in Game Studio then leaves its baseline as it is. `new-game` and `real-window` show the whole window.
- Check values in code, as `CheckProperties` does: the comparison accepts one other digit.
- What depends on the machine, such as a path, is painted over: pass its control to `CaptureAsync`.
