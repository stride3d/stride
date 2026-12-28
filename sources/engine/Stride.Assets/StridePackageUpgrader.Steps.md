# Upgrade steps of Stride

Written by `TestUpgradeSteps.StrideStepsMatchTheirList`: run it with `STRIDE_UPDATE_UPGRADE_STEPS=1` to update this file. Steps are only appended to a gate: each ID keeps its step, a removed step is retired in place, and only a whole gate may go.

| ID | Step |
|---|---|
| `Stride-4.1.0-P1` | Target .NET 6, and remove the `Stride` reference of Linux and macOS executables |
| `Stride-4.2.0-P1` | Target .NET 8 instead of .NET 6 |
| `Stride-4.3.0-P1` | Target .NET 10 instead of .NET 8 |
| `Stride-4.4.0-C1` | Read the `PixelFormat` helpers `IsSRgb`, `IsHDR`, `Is32bppWithAlpha` and `SizeInBytes` as properties |
| `Stride-4.4.0-C2` | Rename the parameter `count` of the `IndexBufferBinding` constructor to `indexCount` |
| `Stride-4.4.0-C3` | Move the memory helpers of `Utilities` to `MemoryUtilities` |
| `Stride-4.4.0-C4` | Remove the uses of the graphics device reload and reset hooks |
| `Stride-4.4.0-C5` | Remove the unused `using` directives of `SharpDX`, `SharpFont`, `Vortice`, `Stride.Core.Shaders` |
| `Stride-4.4.0-P1` | Reference `Stride.AssetCompiler`, and rename the generated `.sdsl.cs` and `.sdfx.cs` files to `.bak` |
| `Stride-4.4.2-P1` | Declare effects with `effect` instead of `shader` in `.sdfx` files |
| `Stride-4.5.0-C1` | Use `Game.Audio` as an extension member of `Stride.Audio` |
| `Stride-4.5.0-C2` | Add `[EffectKeys]` to the types that hold static `ParameterKey` fields (may change behaviour silently) |
| `Stride-4.5.0-C3` | Pass what the `Dispatcher` callbacks capture as a state, to static lambdas |
| `Stride-4.5.0-P1` | Add a `Stride.Audio` reference, since audio left `Stride.Engine` |
| `Stride-4.5.0-P2` | Add the plugin packages whose assets the project has |
| `Stride-4.5.1-C1` | Replace the `CommandList` members that only some graphics APIs had |
| `Stride-4.5.2-C1` | Remove the assignments and subscriptions of `BepuSimulation.MaxStepPerFrame` |
| `Stride-4.5.3-C1` | Add `CaptureState` to the classes that implement `IInputDevice` |
| `Stride-4.5.3-C2` | Move the overrides of `GamePadDeviceBase.State` to `protected RawState` |
| `Stride-4.5.4-C1` | Move the overrides of the `TouchController` queries to their `protected` raw members, such as `Trigger` to `RawTrigger` |
| `Stride-4.5.5-P1` | Change the `osx-x64` runtime of macOS projects to `osx-arm64` |
| `Stride-4.5.7-P1` | Raise the minimum Android version (`SupportedOSPlatformVersion`) of Android projects to Android 13 (API 33) |
| `Stride-4.5.8-P1` | Give an executable that names no platform the platform of the machine that upgrades it (`net10.0-windows` on Windows), since such an executable now runs on every desktop OS, with Vulkan only |
| `Stride-4.5.9-P1` | Set `StrideContainsAssetTypes` on a library that targets Windows only, since the asset compiler and Game Studio now load such a library only when it asks for it |
| `Stride-4.5.10-C1` | Use `Game.VRDeviceSystem` and `ForwardRenderer.VRSettings` as extension members of `Stride.VirtualReality` |
| `Stride-4.5.10-C2` | Move the VR compositing types to `Stride.VirtualReality`, and rename `VRRendererSettings` to `VRHeadsetProvider` |
| `Stride-4.5.10-C3` | Use `VRApi.OpenXR` in place of `VRApi.Oculus`, whose API is gone (may change behaviour silently) |
| `Stride-4.5.10-P1` | Add a `Stride.VirtualReality` reference to a project that uses VR, since VR left `Stride.Engine` |
| `Stride-4.5.11-P1` | Declare the textures, samplers and buffers of a `cbuffer` block in an `rgroup` of the same name in `.sdsl` files |
| `Stride-4.5.12-P1` | Write `SamplerState` in place of the types `sampler` and `Sampler` in `.sdsl` files |
| `Stride-4.6.1-C1` | Use the `System.Numerics` types for `Vector2`, `Vector3`, `Vector4`, `Quaternion`, `Matrix` (`Matrix4x4`) and `Plane`, and `System.Half` for `Half` (may change behaviour silently) |
| `Stride-4.6.2-C1` | Call the functions of the colors, the bounding types, the rectangles, `Ray` and `CollisionHelper` without `ref`, and use the result they return |
| `Stride-4.6.3-C1` | Replace `GraphicsResourceUsage` with `CpuAccess`: `Default` and `Immutable` become `None`, `Dynamic` becomes `Write` and `Staging` becomes `Read`; the usage of a Texture goes where it is `Default`, `Immutable` or `Dynamic` |
| `Stride-4.6.3-C2` | Remove the calls of `TextureDescription.ToCloneableDescription` |
| `Stride-4.6.3-C3` | Remove the `allocator` argument of the `ResourceGroupAllocator` constructor |
| `Stride-4.6.3-C4` | Remove the calls of `ResourceGroupAllocator.Flush` |
| `Stride-4.6.3-C5` | Read back with `ReadBack` and `Wait` instead of the blocking `GetData`, `GetDataAsImage` and `Save` of `Buffer` and `Texture` |
| `Stride-4.6.3-C6` | Rename `ImageReadback.IsResultAvailable` to `IsReady`, and remove the assignments of `ImageReadback.ForceGetLatestBlocking` (may change behaviour silently) |
