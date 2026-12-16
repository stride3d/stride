// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Globalization;
using Stride.Core.Annotations;

namespace Stride.Core.Presentation.ValueConverters
{
    /// <summary>
    /// Converts the type to its namespace, or to the namespace of <c>T</c> for <c>Nullable&lt;T&gt;</c>.
    /// </summary>
    public class TypeToNamespace : OneWayValueConverter<TypeToNamespace>
    {
        /// <inheritdoc/>
        public override object Convert(object value, [NotNull] Type targetType, object parameter, CultureInfo culture)
        {
            if (value is null)
                return null;

            var type = (Type)value;
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (parameter is null)
                return type.Namespace;
            return parameter.ToString().Replace("$", type.Namespace);
        }
    }
}
