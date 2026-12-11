# Diagnostics warning STRDIAG006

> Invalid [`DataMemberMode`](xref:Stride.Core.DataMemberMode) for the specified member ___. A `public`/`internal`/`internal protected` setter is required for [`DataMemberMode.Assign`](xref:Stride.Core.DataMemberMode.Assign).

## Explanation

Properties using [`DataMemberMode.Assign`](xref:Stride.Core.DataMemberMode.Assign) **need to have a setter with the `public`, `internal` or `internal protected` accessibility modifier.** This mode makes it possible to assign new objects to the property's value, which isn't possible when the serializer can't access its setter.

## Example

```csharp
using Stride.Core;

public class InvalidExamples
{
    // Non-existent setters count as invisible
    [DataMember(DataMemberMode.Assign)]
    public int Property1 { get; }

    [DataMember(DataMemberMode.Assign)]
    public int Property2 { get; private set; }
    
    [DataMember(DataMemberMode.Assign)]
    public int Property3 { get; protected set; }
    
    [DataMember(DataMemberMode.Assign)]
    public int Property4 { get; private protected set; }
}
```

## Solution

To resolve the warning, increase the accessibility of the property's setter to `public`/`internal`/`internal protected` or remove the explicit mention of `DataMemberMode.Assign`.

## References

* [Serialization](../manual/scripts/serialization.md)
