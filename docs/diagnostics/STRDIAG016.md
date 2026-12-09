# Diagnostics warning STRDIAG016

> Type ___ declares a static field whose type derives from ParameterKey, but is not marked with [`[EffectKeys]`](xref:Stride.Rendering.EffectKeysAttribute).

## Explanation

This warning occurs when the [`[EffectKeys]`](xref:Stride.Rendering.EffectKeysAttribute) attribute is missing from a class that has a static [`ParameterKey`](xref:Stride.Rendering.ParameterKey) field, or one that derives from [`ParameterKey`](xref:Stride.Rendering.ParameterKey).

## Example

Here's an example that would cause this issue:

```csharp
// Missing [EffectKeys] attribute
public static class MyEffectKeys
{
    // ValueParameterKey derives from ParameterKey
    public static readonly ValueParameterKey<float> Intensity = ParameterKey.NewValue(1f);
}
```

Adding the missing attribute resolves the problem.

```csharp
[EffectKeys]
public static class MyEffectKeys
{
    // ValueParameterKey derives from ParameterKey
    public static readonly ValueParameterKey<float> Intensity = ParameterKey.NewValue(1f);
}
```

## Solution

Add the [`[EffectKeys]`](xref:Stride.Rendering.EffectKeysAttribute) attribute to the offending class.

## References

* [Effects and shaders](../manual/graphics/effects-and-shaders/index.md)
* [EffectKeysAttribute](xref:Stride.Rendering.EffectKeysAttribute)
