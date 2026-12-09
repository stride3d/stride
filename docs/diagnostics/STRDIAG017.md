# Diagnostics warning STRDIAG017

> The [`[EffectKeys]`](xref:Stride.Rendering.EffectKeysAttribute) attribute cannot be applied to generic type ___.

## Explanation

This warning occurs when the [`[EffectKeys]`](xref:Stride.Rendering.EffectKeysAttribute) attribute is used on a generic class (e.g. `[EffectKeys] public class Example<T>`) or an inner class that belongs to a generic class (e.g. `public class Outer<T> { [EffectKeys] public class Inner { } }`). Doing this isn't allowed.

## Example

```csharp
// Not allowed
[EffectKeys]
public class GenericClass<T>
{
    public static readonly ValueParameterKey<T> Intensity = ParameterKey.NewValue(default);
}

// Not allowed
[EffectKeys]
public class GenericClassWithNonGenericParameters<T>
{
    public static readonly ValueParameterKey<float> Intensity = ParameterKey.NewValue(1f);
}

public class OuterGenericClass<T>
{
    // Using [EffectKeys] on a class that's inside a generic class isn't allowed either
    [EffectKeys]
    public class InnerEffectKeysClass
    {
        public static readonly ValueParameterKey<float> Intensity = ParameterKey.NewValue(1f);
    }
}
```

## Solution

Move your keys out of the generic class or remove [`[EffectKeys]`](xref:Stride.Rendering.EffectKeysAttribute) and create new classes with that attribute that derive from the original offending class.

```csharp
// Removed [EffectKeys]
public class MyGenericKeys<T>
{
    public static readonly ValueParameterKey<T> Key = ParameterKey.NewValue(default);
}

[EffectKeys]
public class IntKeys : MyGenericKeys<int> { }
[EffectKeys]
public class FloatKeys : MyGenericKeys<float> { }
[EffectKeys]
public class DoubleKeys : MyGenericKeys<double> { }
```

## References

* [Effects and shaders](../manual/graphics/effects-and-shaders/index.md)
* [EffectKeysAttribute](xref:Stride.Rendering.EffectKeysAttribute)
