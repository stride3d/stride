# Diagnostics warning STRDIAG005

> The [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute is applied to a read-only member ___ with a non supported type. Only mutable reference types are supported for read-only members.

## Explanation

Exposing read-only properties and fields to the Property grid is **only supported when its value type is mutable,** meaning that it can be changed without re-assigning it. This warning occurs when adding the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute to a member that doesn't match that criteria.

## Example

```csharp
using Stride.Core;
using Stride.Core.Mathematics;

public class Example
{
    // You can't change the value without re-assigning it to 'ImmutableField'
    [DataMember]
    public readonly int ImmutableField;
    
    // You can't change the value without re-assigning it to 'ImmutableProperty'
    // Vector2 is a struct, meaning that it can't be mutated
    [DataMember]
    public Vector2 ImmutableProperty { get; }

    // This is valid
    // You can change properties in MyCustomClass without re-assigning 'MutableProperty'
    [DataMember]
    public readonly MyCustomClass MutableProperty { get; } = new();
}
```

## Solution

To resolve the warning for fields, remove the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute or the `readonly` modifier.

To resolve the warning for properties, alter the type of the property to a supported one, add a setter, or remove the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute.

## References

* [Serialization](../manual/scripts/serialization.md)
