# Diagnostics warning STRDIAG018

> The callback passed to ___ allocates on each call. Use a static lambda or a static method, and pass what it needs through the state parameter.

## Explanation

This warning occurs when trying to use a **non-static lambda function** in one of the [`Dispatcher`](xref:Stride.Core.Threading.Dispatcher) methods. Doing this can result in **unintended behaviour**, as the dispatcher runs the function on **multiple threads**.

## Example

```csharp
public void HandleElement(FastCollection<Transform> children, int index)
{
    // Do something
}

public void RunDispatcher(Transform parent)
{
    // You shouldn't use a non-static method
    Dispatcher.For(0, parent.Transform.Children.Count, parent.Transform.Children, HandleElement);
    // Non-static lambda functions also shouldn't be used
    Dispatcher.For(0, parent.Transform.Children.Count, parent.Transform.Children, (children, index) =>
    {
        children[index].Entity.Name = $"Child {index}";
    });
}
```

## Solution

Use a static lambda definition or a static method in your [`Dispatcher`](xref:Stride.Core.Threading.Dispatcher) calls.

```csharp
Dispatcher.For(0, myCollection.Count(), myCollection, StaticProcessElementMethod);
Dispatcher.For(0, myCollection.Count(), myCollection, static (elements, index) => { ... });
```

## References

* [Dispatcher](xref:Stride.Core.Threading.Dispatcher)
