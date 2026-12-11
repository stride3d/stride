# Diagnostics warning STRDIAG009

> The member ___ implements `IDictionary<T,K>` with an unsupported type for its key. Only primitive types (e.g. `int`, `float`, `etc`.), strings and enums are supported as a dictionary key in serialization. When used in other contexts, the warning may not apply and can be suppressed.

## Explanation

By default, Stride serializers only support primitive types, strings and enums as keys in an `IDictionary`. However, it is possible to extend this support, making the warning not entirely accurate in all cases.

## Example

```csharp
using Stride.Core;

public class Example
{
    [DataMember]
    public Dictionary<ClassType, AnyType> MyDictionary;

    [DataMember]
    public Dictionary<StructType, AnyType> MyDictionary;

    [DataMember]
    public Dictionary<InterfaceType, AnyType> MyDictionary;
}
```

## Solution

To resolve the warning, remove the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute from the offending member, or if it doesn't have one, add [`[DataMemberIgnore]`](xref:Stride.Core.DataMemberIgnoreAttribute).

You can also change the key of the `IDictionary` to a supported type. If your type works properly and still causes the warning, consider suppressing it in your IDE.

## References

* [Serialization](../manual/scripts/serialization.md)
