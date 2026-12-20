# Embedding Stride in a UI application

Stride normally creates and owns its window. An embedding host gives Stride a surface inside a UI control instead, so a game runs as part of a page while the page keeps its own layout and controls.

## WinUI 3

`Stride.WinUI.StrideView` is a `UserControl` that wraps a `SwapChainPanel`.

```xml
<winui:StrideView x:Name="StrideView" />
```

```csharp
StrideView.Start(new MyGame());
```

The application defines its own `Game` subclass and builds its scene there, for example in `LoadContent`. `Start` hands the game to the view, which owns it from then on: stopping the game disposes it, so starting again needs a new `Game` instance. The view starts the game when it is loaded and has a non-zero size, and stops it when it is unloaded. Like any WinUI control, it is used from the UI thread.

Tab moves the focus to the next control of the page, as with other controls. Set `AcceptsTab` to give the Tab key to the game instead.

The sample, `Stride.WinUI.Sample`, isn't in `Stride.slnx`: open `sources/plugins/Embedding/Stride.WinUI.slnx` to build and run it.

### How it works

- `GameHost`, in `sources/plugins/Embedding/Shared` and compiled into each host assembly, owns the game thread and starts, stops and disposes the game. The view only gives it the panel and the input, through `IGameHostView` and `IGameHostInput`.
- The game loop runs on a background thread. The UI thread only takes snapshots of the panel (size, composition scale, focus, visibility) and raises `ISwapChainPanelProvider.SizeChanged` and `FocusChanged`. `GameWindowWinUI3` raises `ClientSizeChanged` for a new size on the game thread, before the next frame, as the other game windows do.
- `GameContextWinUI3` and `GameWindowWinUI3` (in `Stride.Games`) connect the provider to the graphics device. The Direct3D presenter creates a composition swap chain (`CreateSwapChainForComposition`) for this context, hands it to the panel through `ISwapChainPanelProvider.SetSwapChain`, and applies the inverse of the composition scale with `SetMatrixTransform`, so the back buffer has the panel's size in pixels.
- `ISwapChainPanelProvider.SetSwapChain` runs on the UI thread: the game thread waits for it when it attaches a swap chain, and doesn't wait when it detaches one.
- `GameHost` adds a game system that runs on the game thread before the input system (`InputSystem.DefaultUpdateOrder - 1`). It stops the game when the view asked for it, and moves the pointer and keyboard events that `WinUIInputBridge` queued on the UI thread into a simulated input source.

### Changing the scene from UI code

UI events run on the UI thread, and the scene runs on the game thread. Changing an entity from a slider handler races with the update and draw of the game. The sample sets fields of its game class from the UI and applies them in `Update`, on the game thread.

### Limitations

- Input is mouse and keyboard only: touch and pen arrive as the left mouse button, and there's no text input for `EditText`.
- The simulated mouse has a surface of 1 × 1, so `Input.AbsoluteMousePosition` and `Input.AbsoluteMouseDelta` are in 0..1 units, like `Input.MousePosition`, not in pixels.
- Direct3D 11 and 12 only: a `SwapChainPanel` takes a DXGI swap chain, so Vulkan throws an error for this context.
- The swap chain is opaque and has no MSAA: render to a multisampled target and resolve it instead.
- `IsMouseVisible` and locking the mouse position don't change the cursor.
