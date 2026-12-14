// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.CompilerServices;

namespace Stride.Rendering;

/// <summary>
/// Reads and writes the value of a <see cref="ValueParameterKey{T}"/> in the bytes that are copied to a cbuffer.
/// </summary>
/// <remarks>
/// A bool takes 4 bytes in a cbuffer, where the shader reads a uint: it is written as a 32-bit 1 or 0, not as the 1 byte of a C# bool.
/// </remarks>
internal static class ValueParameterStorage
{
    public static int SizeOf<T>() => typeof(T) == typeof(bool) ? sizeof(uint) : Unsafe.SizeOf<T>();

    public static unsafe void Write<T>(void* destination, T value)
    {
        if (typeof(T) == typeof(bool))
            Unsafe.Write(destination, Unsafe.As<T, bool>(ref value) ? 1u : 0u);
        else
            Unsafe.Write(destination, value);
    }

    public static unsafe T Read<T>(void* source)
    {
        if (typeof(T) == typeof(bool))
        {
            var value = Unsafe.Read<uint>(source) != 0;
            return Unsafe.As<bool, T>(ref value);
        }
        return Unsafe.Read<T>(source);
    }
}
