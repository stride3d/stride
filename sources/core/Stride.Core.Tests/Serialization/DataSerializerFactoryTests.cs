// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Reflection;
using System.Reflection.Emit;
using Stride.Core.Serialization;
using Stride.Core.Storage;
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

    [Fact]
    public void AnAssemblyRegisteredWhileASelectorRebuildsItsSerializersIsSeen()
    {
        var first = CreateAssemblySerializers(typeof(FirstType), "Stride.Test.Alias." + Guid.NewGuid().ToString("N"));
        AddSerializer(first, typeof(FirstType), typeof(RegisteringSerializer));
        var second = CreateAssemblySerializers(typeof(SecondType), "Stride.Test.Alias." + Guid.NewGuid().ToString("N"));
        AddSerializer(second, typeof(SecondType), typeof(SecondSerializer));
        var selector = new SerializerSelector("Default");
        DataSerializerFactory.RegisterSerializationAssembly(first);
        try
        {
            // The selector creates the serializer of the first assembly, which registers the second one
            RegisteringSerializer.Created = () => DataSerializerFactory.RegisterSerializationAssembly(second);
            Assert.IsType<RegisteringSerializer>(selector.GetSerializer(typeof(FirstType)));
            Assert.Null(RegisteringSerializer.Created);

            Assert.IsType<SecondSerializer>(selector.GetSerializer(typeof(SecondType)));
        }
        finally
        {
            RegisteringSerializer.Created = null;
            DataSerializerFactory.UnregisterSerializationAssembly(second.Assembly);
            DataSerializerFactory.UnregisterSerializationAssembly(first.Assembly);
        }
    }

    private static void AddSerializer(AssemblySerializers serializers, Type type, Type serializerType)
    {
        var id = ObjectId.FromBytes(System.Text.Encoding.UTF8.GetBytes(serializers.Assembly.FullName + type.FullName));
        serializers.Profiles.Add("Default", [new AssemblySerializerEntry(id, type, serializerType)]);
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

    private sealed class RegisteringSerializer : DataSerializer<FirstType>
    {
        // Of this thread only: the shared selectors create this serializer too, on the threads of other tests
        [ThreadStatic]
        public static Action? Created;

        public RegisteringSerializer()
        {
            var created = Created;
            Created = null;
            created?.Invoke();
        }

        public override void Serialize(ref FirstType obj, ArchiveMode mode, SerializationStream stream)
        {
        }
    }

    private sealed class SecondSerializer : DataSerializer<SecondType>
    {
        public override void Serialize(ref SecondType obj, ArchiveMode mode, SerializationStream stream)
        {
        }
    }
}
