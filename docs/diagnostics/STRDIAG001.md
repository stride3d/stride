# Diagnostics warning STRDIAG001

> The [`[DataContract]`](xref:Stride.Core.DataContractAttribute) is not valid for the type ___. You have to change its accessor to public or internal.

## Explanation

The [`[DataContract]`](xref:Stride.Core.DataContractAttribute) can only be applied to `public`/`internal` types. Lower access modifiers (such as `private`) will cause this warning.

## Example

Here are examples of classes where using [`[DataContract]`](xref:Stride.Core.DataContractAttribute) would trigger the warning.

```csharp
using Stride.Core;

[DataContract]
private class PrivateClass { }

public class OuterClass
{
    [DataContract]
    private class InnerClass { }
}

[DataContract]
file class FileScopedClass { }
```

## Solution

To resolve the warning, increase the accessibility of the type to `public`/`internal` or remove the [`[DataContract]`](xref:Stride.Core.DataContractAttribute).

## References

* [Serialization](../manual/scripts/serialization.md)
