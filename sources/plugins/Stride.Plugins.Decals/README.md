# Stride Decals Plugin

This folder houses the Decals plugin implementation for the Stride Game Engine, following a clean, modular architecture located under `sources/plugins/`.

## Key Features
- **Projection on Arbitrary Opaque Geometry**: Decals project correctly onto opaque surfaces.
- **Material Projection**: Supports custom materials projected as decals.
- **Entity Component System Integration**: Integrated via `DecalComponent` and `DecalProcessor`, controlled by entity transform properties and rendered through clustered forward hooks (`MaterialKeys.PixelStageSurfaceFilter`).