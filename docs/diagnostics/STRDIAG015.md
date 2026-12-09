# Diagnostics warning STRDIAG015

> Asset constants for ___ files won't have a type. This asset type was moved out of the engine into an optional plugin ___, so you'll have to add it as a dependency to get typed constants.

## Explanation

This warning occurs whenever one of your project packages contains **assets that were originally included with the engine, but has since been moved to an optional plugin.** This makes it impossible for Stride to include those assets in the [automatically generated `Assets` class](../manual/assets/use-an-asset-in-code.md), as it can't reference the type of the asset.

## Example

If your project contains the [UI page asset](../manual/ui/ui-pages.md), but doesn't reference the `Stride.UI` package, the `Assets` class won't contain a reference to it, as it can't use an asset type which isn't a part of your game.

## Solution

Add the missing package dependency from the error message. For more information on how to do this, see [Dependencies](../manual/files-and-folders/project-packages/dependencies.md).

## References

* [Use an asset in code](../manual/assets/use-an-asset-in-code.md)
* [Dependencies](../manual/files-and-folders/project-packages/dependencies.md)
