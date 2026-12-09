# Diagnostics warning STRDIAG010

> The type ___ doesn't have a **public parameterless constructor**, which is needed for serialization.

## Explanation

Every struct or class serialized by Stride (including scripts) **require a parameterless constructor.** Not having one will cause this warning.

## Example

```csharp
using Stride.Core;

// Class only has a single constructor that takes parameters
// This isn't allowed
[DataContract]
public class InvalidClass(int x, int y) { }

// Here's a different way to define a constructor with parameters
// This also isn't allowed
[DataContract]
public class InvalidClass2
{
    public InvalidClass2(int x, int y) { }
}

[DataContract]
public class ValidClass(int x, int y)
{
    // Adding a parametless constructor will resolve the warning
    public ValidClass() : this(0, 0) { }
}
```

## Solution

To resolve the warning, add a parameterless constructor that can be used by the serializer, or remove the [`[DataContract]`](xref:Stride.Core.DataContractAttribute) attribute from your class (if it's not a [script](../manual/scripts/types-of-script/index.md)), so that it can be skipped during serialization.

## References

* [Serialization](../manual/scripts/serialization.md)
