# Diagnostics warning STRDIAG004

> 1. The property ___ with [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) does not have a getter, which is required for serialization.
> 2. The property ___ with [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) does not have an accessible getter which is required for serialization. A `public`/`internal`/`internal protected` getter is expected.

## Explanation

Properties need an accessible getter in order to be exposed in the Property grid. This warning occurs when adding the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute to a property that **doesn't have a `get` (case 1)** or uses one **without a proper accessibility modifier (case 2)**.

## Example

```csharp
using Stride.Core;

public class Example
{
    // Causes the 1st diagnostics message to appear
    [DataMember]
    public int Value { set; }

    // Causes the 2nd diagnostics message to appear
    [DataMember]
    public string Value { private get; set; }

    // Causes the 2nd diagnostics message to appear
    [DataMember]
    public string Value { protected get; set; }
}
```

## Solution

To resolve the 1st warning, add a getter to the property with a `public`/`internal`/`internal protected` accessibility or remove the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute.

To resolve the 2nd warning, increase the accessibility of the property getter to `public`/`internal`/`internal protected` or remove the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute.

## References

* [Serialization](../manual/scripts/serialization.md)
