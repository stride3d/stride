// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Globalization;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.ValueConverters;

namespace Stride.Core.Assets.Editor.View.ValueConverters;

/// <summary>
/// Converts a log message to its diagnostic code that has a page in the docs (Code column of the asset errors), or null.
/// </summary>
public sealed class LogMessageToDiagnosticCode : OneWayValueConverter<LogMessageToDiagnosticCode>
{
    /// <inheritdoc/>
    public override object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return DiagnosticCodeLink.Find(value as ILogMessage);
    }
}
