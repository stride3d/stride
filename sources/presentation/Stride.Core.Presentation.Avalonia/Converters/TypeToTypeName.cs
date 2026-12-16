// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Globalization;

namespace Stride.Core.Presentation.Avalonia.Converters;

/// <summary>
/// Converts a <see cref="Type"/> to its name, or to <c>T?</c> for <c>Nullable&lt;T&gt;</c>.
/// </summary>
public sealed class TypeToTypeName : OneWayValueConverter<TypeToTypeName>
{
    /// <inheritdoc/>
    public override object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not Type type)
            return null;

        return Nullable.GetUnderlyingType(type) is { } underlyingType ? underlyingType.Name + "?" : type.Name;
    }
}
