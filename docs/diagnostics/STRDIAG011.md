# Diagnostics warning STRDIAG011

> Asset type ___ declares file extension ___, which is missing from `<StrideProjectAssetExtensions>`. Add ___ to `<PropertyGroup>` in the `.csproj` or `.targets` file, so the asset compiler captures it into the `.sdbuild` manifest.

## Explanation

Custom assets that inherit from [`IProjectAsset`](xref:Stride.Core.Assets.IProjectAsset) need to add their extension to the `.csproj` file that they belong to.

## Example

Here's a file that's placed in `MyGame.CustomAssets/Example.cs`.

```csharp
using Stride.Core.Assets;

[DataContract]
[AssetDescription(".example", AllowArchetype = false)]
public sealed class Example : ProjectSourceCodeAsset
{
    
}
```

And here's the `.csproj` file located in `MyGame.CustomAssets/MyGame.CustomAssets.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace>MyGame.CustomAssets</RootNamespace>
  </PropertyGroup>

  ...

</Project>
```

The above project is missing the `<StrideProjectAssetExtensions>` property, which should contain the custom extension used by `Example.cs`. Adding it will fix the problem.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace>MyGame.CustomAssets</RootNamespace>
    <StrideProjectAssetExtensions>$(StrideProjectAssetExtensions);.example</StrideProjectAssetExtensions>
  </PropertyGroup>

  ...

</Project>
```

## Solution

To resolve the warning, simply add the `<StrideProjectAssetExtensions>` property with the correct extension(s) to the `.csproj` file that your asset class belongs to. Make sure that the extension doesn't have a typo in both files.

## References

* [Custom assets](../manual/scripts/custom-assets.md)
