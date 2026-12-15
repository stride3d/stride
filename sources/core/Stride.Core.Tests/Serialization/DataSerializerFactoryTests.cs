// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Reflection;
using System.Reflection.Emit;
using Stride.Core.Serialization;
using Xunit;

namespace Stride.Core.Tests.Serialization;

public class DataSerializerFactoryTests
{
    [Fact]
    public void AnAssemblyWhoseAliasIsTakenIsNotLeftRegistered()
    {
        var alias = "Stride.Test.Alias." + Guid.NewGuid().ToString("N");
        var registered = CreateAssemblySerializers(typeof(FirstType), alias);
        var duplicate = CreateAssemblySerializers(typeof(SecondType), alias);
        var unrelated = CreateAssemblySerializers(typeof(SecondType), alias + ".Unrelated");
        DataSerializerFactory.RegisterSerializationAssembly(registered);
        DataSerializerFactory.RegisterSerializationAssembly(unrelated);
        try
        {
            Assert.Throws<InvalidOperationException>(() => DataSerializerFactory.RegisterSerializationAssembly(duplicate));

            // Registers the serializers of the other registered assemblies again
            DataSerializerFactory.UnregisterSerializationAssembly(unrelated.Assembly);
        }
        finally
        {
            DataSerializerFactory.UnregisterSerializationAssembly(unrelated.Assembly);
            DataSerializerFactory.UnregisterSerializationAssembly(duplicate.Assembly);
            DataSerializerFactory.UnregisterSerializationAssembly(registered.Assembly);
        }
    }

    private static AssemblySerializers CreateAssemblySerializers(Type type, string alias)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Stride.Test.Serializers." + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
        var serializers = new AssemblySerializers(assembly);
        serializers.DataContractAliases.Add(new AssemblySerializers.DataContractAlias(alias, type, false));
        return serializers;
    }

    private sealed class FirstType;

    private sealed class SecondType;
}
