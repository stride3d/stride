// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.RegularExpressions;

namespace Stride.Core.Presentation.Core;

public partial class NaturalStringComparer : IComparer<string>
{
    private static readonly Regex NumericRegex = GetNumericRegex();
    private readonly StringComparison comparison;

    public NaturalStringComparer(StringComparison comparison = StringComparison.InvariantCultureIgnoreCase)
    {
        this.comparison = comparison;
    }

    public int Compare(string? x, string? y)
    {
        if (x is null && y is null)
            return 0;
        if (x is null)
            return -1;
        if (y is null)
            return 1;

        // Split strings by numbers
        var splitX = NumericRegex.Split(x.Replace(" ", string.Empty));
        var splitY = NumericRegex.Split(y.Replace(" ", string.Empty));

        // The numbers are at the odd indices
        for (var i = 0; i < splitX.Length && i < splitY.Length; i++)
        {
            var result = i % 2 == 1 ? CompareNumbers(splitX[i], splitY[i]) : string.Compare(splitX[i], splitY[i], comparison);
            if (result != 0)
                return result;
        }

        // One string starts with the other: the longer one has more numeric patterns and comes last
        return splitX.Length.CompareTo(splitY.Length);
    }

    /// <summary>
    /// Compares two strings of digits by their value, whatever their length.
    /// </summary>
    private static int CompareNumbers(string x, string y)
    {
        var digitsX = x.AsSpan().TrimStart('0');
        var digitsY = y.AsSpan().TrimStart('0');
        return digitsX.Length != digitsY.Length ? digitsX.Length.CompareTo(digitsY.Length) : digitsX.SequenceCompareTo(digitsY);
    }

    [GeneratedRegex("([0-9]+)")]
    private static partial Regex GetNumericRegex();
}
