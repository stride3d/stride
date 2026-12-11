# Diagnostics warning STRDIAG000

> Member ___ uses both [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) and [`[DataMemberIgnore]`](xref:Stride.Core.DataMemberIgnoreAttribute) attributes, which specify contradictory behaviours. Doing this isn't supported, unless the member also has the [`[DataMemberUpdatable]`](xref:Stride.Updater.DataMemberUpdatableAttribute) attribute.

## Explanation

Adding [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) and [`[DataMemberIgnore]`](xref:Stride.Core.DataMemberIgnoreAttribute) to the same member is not supported. It would mean the serializer **should serialize the member and ignore it at the same time,** which doesn't make sense.

> [!NOTE]
> The [`[DataMemberUpdatable]`](xref:Stride.Updater.DataMemberUpdatableAttribute) makes the combination valid again as it negates the [`[DataMemberIgnore]`](xref:Stride.Core.DataMemberIgnoreAttribute) for the binary serializer.

## Example

The following example generates STRDIAG000 on each property:

```csharp
using Stride.Core;

public class Example
{
    [DataMember]
    [DataMemberIgnore]
    public int Value { get; set; }

    [DataMember]
    [DataMemberIgnore]
    public int Value;
}
```
> [!NOTE]
> There is a special case if the [`[DataMemberUpdatable]`](xref:Stride.Updater.DataMemberUpdatableAttribute) is applied. This Attribute negates the [`[DataMemberIgnore]`](xref:Stride.Core.DataMemberIgnoreAttribute) for the binary Serializer, so it becomes valid again.
> 
> ```csharp
> using Stride.Core;
> 
> public class Example
> {
>     [DataMember]
>     [DataMemberIgnore]
>     [DataMemberUpdatable]
>     public int Value { get; set; }
> }
> ```

## Solution

To resolve the warning, **pick either the [`[DataMember]`](xref:Stride.Core.DataMemberAttribute) or the [`[DataMemberIgnore]`](xref:Stride.Core.DataMemberIgnoreAttribute) attribute** depending on if you want your member to be serialized (which would expose it in the Property grid) or not.

## References

* [Serialization](../manual/scripts/serialization.md)
