// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Extensions;
using Stride.Core.Reflection;
using Xunit;

namespace Stride.Core.Design.Tests.Extensions;

/// <summary>
/// Tests for the <see cref="TypeDescriptorExtensions"/> class.
/// </summary>
public class TestTypeDescriptorExtensions
{
    [Fact]
    public void GetInheritedInstantiableTypes_ShouldNotReturnOpenGenericTypes()
    {
        var assembly = typeof(TestTypeDescriptorExtensions).Assembly;
        AssemblyRegistry.Register(assembly, AssemblyCommonCategories.Assets);
        try
        {
            var types = typeof(InstantiableTypeBase).GetInheritedInstantiableTypes();

            Assert.Equal([typeof(ClosedGenericInstantiableType), typeof(InstantiableType)], types.OrderBy(x => x.Name));
        }
        finally
        {
            AssemblyRegistry.Unregister(assembly);
        }
    }
}

// Not nested in the test class: the assembly processor does not support nested generic types with a data contract.
[DataContract(Inherited = true)]
public abstract class InstantiableTypeBase;

public class InstantiableType : InstantiableTypeBase;

public class GenericInstantiableType<T> : InstantiableTypeBase;

public class ClosedGenericInstantiableType : GenericInstantiableType<int>;
