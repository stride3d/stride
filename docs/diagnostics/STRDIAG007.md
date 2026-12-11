# Diagnostics warning STRDIAG007

> Invalid [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute on the member ___. A Delegate is not serializable.

## Explanation

Delegates (e.g. `Action`) can't be serialized, therefore the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) is always invalid when applied to a delegate member.

## Example

```csharp
using Stride.Core;

public class Example
{
    // This won't work
    [DataMember]
    public Action SomeDelegate;

    // This also won't work
    [DataMember]
    public Action SomeDelegate2 { get; set; }
}
```

## Solution

To resolve the warning, remove the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) attribute from the offending members.

## References

* [Serialization](../manual/scripts/serialization.md)
