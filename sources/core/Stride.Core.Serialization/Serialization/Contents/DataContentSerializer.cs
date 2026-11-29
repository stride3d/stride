// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#pragma warning disable SA1402 // File may only contain a single class

using System.Diagnostics.CodeAnalysis;

namespace Stride.Core.Serialization.Contents;

/// <summary>
/// ContentSerializer that simply defers serialization to low level serialization.
/// </summary>
/// <typeparam name="T">The type to serialize.</typeparam>
public class DataContentSerializer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T> : ContentSerializerBase<T>
{
    private readonly DataContentSerializerHelper<T> dataSerializerHelper = new();

    public override void Serialize(ContentSerializerContext context, SerializationStream stream, T obj)
    {
        dataSerializerHelper.Serialize(context, stream, obj);
    }
}

public class DataContentSerializerHelper<T>
{
    private DataSerializer<T>? dataSerializer;

    public void Serialize(ContentSerializerContext context, SerializationStream stream, T obj)
    {
        // Get serializer
        // Note: Currently registered serializer is the content reference one
        // However, we would like to serialize the actual type here
        var serializer = Volatile.Read(ref dataSerializer);
        if (serializer == null)
        {
            var dataSerializerType = DataSerializerFactory.GetSerializer("Default", typeof(T)).SerializerType;
            if (dataSerializerType == null)
                throw new InvalidOperationException($"Could not find a serializer for type {typeof(T)}");
            serializer = (DataSerializer<T>)Activator.CreateInstance(dataSerializerType)!;
            // Shared by the threads that load content: publish it only once initialized.
            serializer.Initialize(stream.Context.SerializerSelector);
            Volatile.Write(ref dataSerializer, serializer);
        }

        // Serialize object
        stream.SerializeExtended(ref obj, context.Mode, serializer);
    }
}
