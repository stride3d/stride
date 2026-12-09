# Diagnostics warning STRDIAG008

> Serialization of struct member ___ with the `fixed` modifier isn't supported. Consider adding the [`[DataMemberIgnore]`](xref:Stride.Core.DataMemberIgnoreAttribute) attribute to it.

## Explanation

**Stride doesn't support serializing members using the `fixed` modifier.** This warning occurs when a member that would typically be serialized uses that modifier.

## Example

```csharp
using Stride.Core;

public unsafe struct Example
{
    [DataMember]
    public fixed byte Value[10];
}
```

## Solution

To resolve the warning, add the [`[DataMemberIgnore]`](xref:Stride.Core.DataMemberAttribute) attribute to the offending member.

## References

* [Serialization](../manual/scripts/serialization.md)
