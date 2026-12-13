# Scene Sync in Game Studio

Build the Windows editor from this checkout using the [source build instructions](README.md), then open a Stride project with a Windows executable target. Scene Sync runs the project's existing entry point in a separate player process. The initial preview was tested on stock 4.4.3 projects on Windows x64 with Direct3D 11.

## Try Scene Sync

1. Open a scene included in the game build and select its editor tab. Select the Windows executable project.
2. Turn on **Scene Sync** beside **Play**, then press **Play**. The game starts in its own window using its normal entry point.
3. Edit an entity's position, rotation or scale in the inspector. Sprite tint and the Enabled property of activable components also synchronize in both directions. Other properties use the saved build. Game-side updates wait while you type into an inspector field.
4. Press **Stop**. Game Studio restores your pre-Play edits and Undo/Redo history. Save is disabled during the session. Turn off Scene Sync to use the usual launch command.

## Editor changes

Script reloads track collectible assembly revisions and their dependencies. Game Studio retires open scene renderers before swapping scripts, restores the tabs, and coordinates Play with script Undo/Redo. Failed installs roll back. The fixes also cover build-completion callbacks, scene listeners, keyboard event reentry and disposal, WPF property watchers, D3D11 context ownership and XAudio2 shutdown.

The editor adds a configurable accent and status bar, per-project maximized window placement, property-grid and hierarchy input improvements, asset result filtering, folder navigation, and recycling of asset tiles. Source folders follow each project's declared layout.

## Verification

The editor tests are in [tests/editor](../../tests/editor). `SceneSyncPreview` exercises the toolbar, draft restoration and history on a generated project. `StockProjectReload` modifies and restores the template's camera script, then checks script Undo, Redo and Play against the actual assembly revisions. Use a disposable stock project for this test and set `STRIDE_TEST_DISPOSABLE_PROJECT` to its absolute root. `PreviewRegressions` exercises the native, WPF, history and synchronization cases in an isolated test process. Use the [editor test host](../../sources/editor/Stride.GameStudio.AutoTesting) and a separate test profile (`STRIDE_TEST_EDITOR_PROFILE`) when running the fixtures.
