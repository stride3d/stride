// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Globalization;

namespace Stride.AssetCompiler
{
    /// <summary>
    /// Writes durations as the build output shows them: <c>4.8s</c>, then <c>12m 14s</c> past a minute.
    /// </summary>
    internal static class BuildDuration
    {
        public static string Format(TimeSpan duration)
        {
            if (duration.TotalSeconds < 60)
                return string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(duration.TotalSeconds * 10) / 10:0.0}s");
            if (duration.TotalHours < 1)
                return $"{(int)duration.TotalMinutes}m {duration.Seconds:00}s";
            return $"{(int)duration.TotalHours}h {duration.Minutes:00}m";
        }
    }
}
