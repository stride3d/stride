// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.DotNetEnvironment;

/// <summary>A runtime or SDK folder version (<c>11.0.0-rc.1.25451.107</c>); a release orders above any prerelease of the same number.</summary>
public readonly record struct DotNetVersion(int Major, int Minor, int Patch, string Prerelease, string Text) : IComparable<DotNetVersion>
{
    public static bool TryParse(string? text, out DotNetVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(text))
            return false;
        var dash = text.IndexOf('-');
        var numbers = (dash < 0 ? text : text[..dash]).Split('.');
        if (numbers.Length is < 2 or > 3 || !int.TryParse(numbers[0], out var major) || !int.TryParse(numbers[1], out var minor))
            return false;
        var patch = 0;
        if (numbers.Length == 3 && !int.TryParse(numbers[2], out patch))
            return false;
        version = new DotNetVersion(major, minor, patch, dash < 0 ? "" : text[(dash + 1)..], text);
        return true;
    }

    public int CompareTo(DotNetVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result == 0) result = Minor.CompareTo(other.Minor);
        if (result == 0) result = Patch.CompareTo(other.Patch);
        if (result != 0) return result;
        if (Prerelease.Length == 0 || other.Prerelease.Length == 0)
            return other.Prerelease.Length.CompareTo(Prerelease.Length);
        return string.CompareOrdinal(Prerelease, other.Prerelease);
    }

    public override string ToString() => Text;
}
