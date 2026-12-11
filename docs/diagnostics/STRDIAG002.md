# Diagnostics warning STRDIAG002

> The '[DataMemberMode.Content](xref:Stride.Core.DataMemberMode)' is not valid for member ___. This mode only supports members that use a mutable reference type.

## Explanation

Member that use [DataMemberMode.Content](xref:Stride.Core.DataMemberMode) need to use a mutable value type (e.g. a class). Immutable types in this context mean non-reference types (e.g. `int`, `struct`) and strings.

## Example

The following example generates STRDIAG002 on each property:

```csharp
using Stride.Core;

public class Example
{
    [DataMember(DataMemberMode.Content)]
    public int Value { get; set; }

    [DataMember(DataMemberMode.Content)]
    public string Value;
}
```

## Solution

To resolve the warning, pick either a reference type for the member (e.g. a class) or use [`DataMemberMode.Assign`](xref:Stride.Core.DataMemberMode) if you want to use immutable types.

## References

* [DataMemberMode](xref:Stride.Core.DataMemberMode)
