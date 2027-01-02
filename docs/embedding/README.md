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
- The game loop runs on a background thread. The UI thread only takes snapshots of the panel (size, composition scale, focus, visibility) and raises `IHostSurface.SizeChanged` and `FocusChanged`. `GameWindowHosted` raises `ClientSizeChanged` for a new size on the game thread, before the next frame, as the other game windows do.
- `GameContextHosted` and `GameWindowHosted` (in `Stride.Games`) connect the provider to the graphics device. The Direct3D presenter creates a composition swap chain (`CreateSwapChainForComposition`) for an `ISwapChainPanelProvider`, hands it to the panel through `ISwapChainPanelProvider.SetSwapChain`, and applies the inverse of the composition scale with `SetMatrixTransform`, so the back buffer has the panel's size in pixels.
- `ISwapChainPanelProvider.SetSwapChain` runs on the UI thread: the game thread waits for it when it attaches a swap chain, and doesn't wait when it detaches one.
- `GameHost` adds a game system that runs on the game thread before the input system (`InputSystem.DefaultUpdateOrder - 1`). It stops the game when the view asked for it, and moves the pointer and keyboard events that `WinUIInputBridge` queued on the UI thread into a simulated input source.

### Changing the scene from UI code

UI events run on the UI thread, and the scene runs on the game thread. Changing an entity from a slider handler races with the update and draw of the game. The sample sets fields of its game class from the UI and applies them in `Update`, on the game thread.

### Limitations

- Input is mouse and keyboard only: touch and pen arrive as the left mouse button, and there's no text input for `EditText`.
- The simulated mouse has a surface of 1 × 1, so `Input.AbsoluteMousePosition` and `Input.AbsoluteMouseDelta` are in 0..1 units, like `Input.MousePosition`, not in pixels.
- Direct3D 11 and 12 only: a `SwapChainPanel` takes a DXGI swap chain, so Vulkan throws an error for it.
- The swap chain is opaque and has no MSAA: render to a multisampled target and resolve it instead.
- `IsMouseVisible` and locking the mouse position don't change the cursor.

## .NET MAUI

`Stride.Maui.StrideView` is the MAUI control. Register its handler, place the view in a page and call `Start(Game)`, or set its `Game` property.

```csharp
builder.ConfigureMauiHandlers(handlers => handlers.AddHandler<StrideView, StrideViewHandler>());
```

The control has the same members as the WinUI 3 one: `GameStarted`, `GameStopped`, `GameFaulted`, `IsRunning`, `CurrentGame`, `LastError` and `Stop()`. `StrideViewHandler` creates a native view for each platform:

- **Windows**: `Stride.WinUI.StrideView`, described above.
- **Android**: `StrideSurfaceView`, a `SurfaceView` that gives its `ANativeWindow` to the game through `INativeSurfaceProvider`. The Vulkan presenter creates the surface with `VK_KHR_android_surface`.
- **iOS**: `StrideMetalView`, a `UIView` whose layer is a `CAMetalLayer`. The Vulkan presenter creates the surface with `VK_EXT_metal_surface` (MoltenVK), and creates and destroys the surface and the swap chain on the main thread: MoltenVK changes the layer and observes its view there, which UIKit only allows on the main thread. The sample sets `StrideUISceneManifest` to `false`: Stride then doesn't add its UIKit scene manifest, and MAUI keeps the app lifecycle.

The Android and iOS views run their game in the same `GameHost` as the WinUI 3 view. `GameContextHosted` and `GameWindowHosted` (in `Stride.Games`), also the same as for WinUI 3, give the surface size, visibility and focus to the game loop. The game doesn't draw while the surface is gone (Android) or the app is inactive (iOS). When the native view gives a new surface, the Vulkan presenter recreates its surface and swap chain at the next frame, without restarting the game. Touches go through `TouchInputBridge`: each finger is a pointer, and the first finger also drives the left mouse button. As in the WinUI 3 view, the simulated devices have a surface of 1 × 1, so absolute positions are in 0..1 units too.

The MAUI projects need the `maui` workload, so they're not in `Stride.slnx`: build them and the sample with `sources/plugins/Embedding/Stride.Maui.slnx`.

## Another UI framework

The engine doesn't know the UI framework. It gets an `IHostSurface`, with the size, the visibility and the focus of the view, that also implements one of these two interfaces:

- `ISwapChainPanelProvider`: a panel that takes a DXGI swap chain, for Direct3D 11 and 12.
- `INativeSurfaceProvider`: an `ANativeWindow` on Android or a `CAMetalLayer` on iOS, for Vulkan.

A view that can give one of them runs a game with `game.Run(new GameContextHosted(surface))`, without a change in the engine. What the host does itself, as `GameHost` does for the views above:

- `Run` returns when the game exits, so the host calls it on a thread of its own. The surface moves the calls that the UI framework only allows on its UI thread, such as `SetSwapChain`, to that thread.
- A hosted game has no built-in input source. The host adds its own to `game.Input.Sources`, for example an `InputSourceSimulated`. `game.Input` is null until the game initializes, so `GameHost` adds the source from a game system, on the game thread.
- A game without the focus runs at a lower rate. Set `game.TreatNotFocusedLikeMinimized` to `false` to keep its frame rate while another control has the focus.
