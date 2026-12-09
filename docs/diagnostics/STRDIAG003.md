# Diagnostics warning STRDIAG003

> Member ___ is using the [[DataMember]](xref:Stride.Core.DataMemberAttribute) attribute while being inaccessible to the serializer. You have to use the `public`/`internal`/`internal protected` member access modifier when the [[DataMember]](xref:Stride.Core.DataMemberAttribute) attribute is applied.

## Explanation

This warning occurs when trying to use the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute with a property or field that isn't accessible by the serializer. Currently, **Stride requires the `public`/`internal`/`internal protected` visibility of members** in order to expose them to the Property grid.

> [!NOTE]
> `internal` and `internal protected` modifiers won't be exposed, unless you specify the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute.

## Example

Here are some examples of invalid and valid members:

```csharp
using Stride.Core;

public class InvalidMembers
{
    [DataMember]
    private int PrivateValue { get; set; }

    [DataMember]
    protected string ProtectedValue;
    
    [DataMember]
    private protected string PrivateProtectedValue;
}

public class ValidMembers
{
    [DataMember]
    public int PublicValue { get; set; }

    // Public properties don't need the attribute to be exposed
    public int PublicValueWithoutAttribute { get; set; }

    // Needs the attribute
    [DataMember]
    internal string InternalValue { get; set; }

    // Needs the attribute
    [DataMember]
    protected internal string InternalValue { get; set; }
}
```

## Solution

To resolve the warning, increase the accessibility of the offending member to `public`/`internal`/`internal protected` or remove the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute from it.

## References

* [Serialization](../manual/scripts/serialization.md)
