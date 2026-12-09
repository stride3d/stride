# Diagnostics warning STRDIAG014

> 1. Asset type ___ compiles ___ files to ___, which no referenced assembly declares. Add `[assembly: Stride.Core.Serialization.AssetFileExtension(___, typeof(___))]` to a runtime assembly that games reference and this assembly references (your own runtime project, or ___ if you can change it), so the asset URL constants of games are typed.
> 2. Asset type ___ compiles ___ files to ___, which no referenced assembly declares. Add `[assembly: Stride.Core.Serialization.AssetFileExtension(___, typeof(___))]` to the runtime assembly of this package ___, so the asset URL constants of games are typed.

## Explanation

Custom assets that hold their design-time representation in a different assembly (which is usually the case for plugins) need to register the asset type that should be associated with a given extension using the [`[AssetFileExtension]`](xref:Stride.Core.Serialization.AssetFileExtensionAttribute) attribute.

## Example

Let's say we have a class `EnemyData`, which is meant to represent the run-time version of our custom asset. This class belongs in the `MyGame.EnemyBehaviours` project package.

We then have `EnemyDataAsset` (the design-time representation of the asset) and `EnemyDataAssetCompiler` (the compiler for the asset) in a different project package called `MyGame.EnemyBehaviours.Assets`, which is only used during asset compilation and in the editor. This is also where we define and register our `.gmendat` extension.

**We now have a problem:** Stride doesn't know which class it should use for deserializing a `.gmendat` asset at runtime, because the information about what it represents is in a package that isn't available in the compiled project.

## Solution

Add the following line to any script in the project package that holds your runtime custom asset definition. For organization purposes, we recommend putting it in `Properties/AssetFileExtension.cs`.

```csharp
using Stride.Core.Serialization;

// Create an entry like this for every custom asset defined in your assembly
[assembly: AssetFileExtension(".myExtensionHere" typeof(AssetType))]
```

## References

* [Create a custom asset](../manual/scripts/custom-assets.md)
