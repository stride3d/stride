// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using System.Text.RegularExpressions;
using Stride.Core.Mathematics;
using Stride.Core.Reflection;
using Stride.Core.Storage;

namespace Stride.Core.Presentation.Core;

/// <summary>
/// A static class containing various useful methods and constants.
/// </summary>
public static partial class Utils
{
    /// <summary>
    /// An array of values that can be used for zooming.
    /// </summary>
    public static readonly double[] ZoomFactors = [0.02, 0.05, 0.083, 0.125, 0.167, 0.20, 0.25, 0.333, 0.5, 0.667, 1.0, 1.5, 2.0, 3.0, 4.0, 5.0, 6.0, 8.0, 12.0, 16.0, 24.0];

    /// <summary>
    /// The index of the factor <c>1.0</c> in the <see cref="ZoomFactors"/> array.
    /// </summary>
    public static readonly int ZoomFactorIdentityIndex = 10;

    public static string SplitCamelCase(string input)
    {
        return GetCamelCaseRegex().Replace(input, "$1 ");
    }

    /// <summary>
    /// Gets a color computed from the display name of a type and its <see cref="DisplayAttribute.CustomHue"/>, the same in every process.
    /// </summary>
    public static Color4 GetUniqueColor(this Type type)
    {
        var displayAttribute = TypeDescriptorFactory.Default.AttributeRegistry.GetAttribute<DisplayAttribute>(type);
        // Not string.GetHashCode(), which differs in each process
        var hash = ObjectId.FromBytes(Encoding.UTF8.GetBytes(displayAttribute?.Name ?? type.Name)).Hash1;
        var hue = displayAttribute is { CustomHue: not float.NaN } ? displayAttribute.CustomHue : hash % 360;
        return new ColorHSV(hue, 0.75f + (hash % 101 / 400f), 0.5f + (hash % 151 / 300f), 1).ToColor();
    }

    [GeneratedRegex("([a-z](?=[A-Z])|[A-Z](?=[A-Z][a-z]))")]
    private static partial Regex GetCamelCaseRegex();
}
