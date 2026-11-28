// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.DotNetEnvironment;

/// <summary>
/// The update rules of a launcher package, from the <c>update:</c> line of its description:
/// <c>update: [checkpoint] [reinstall-below=&lt;version&gt;] [setup=&lt;url&gt;] [requires-dotnet=&lt;major&gt;]</c>.
/// Unknown words are skipped, so that a later version can add rules.
/// </summary>
/// <param name="Checkpoint">Every older launcher updates to this package before any newer one.</param>
/// <param name="ReinstallBelow">Launchers below this version install <paramref name="Setup"/> instead of swapping their files.</param>
/// <param name="Setup">The setup of this package.</param>
/// <param name="RequiresDotnet">The lowest .NET SDK major that installs this package: the release that drops a TFM sets it.</param>
internal sealed record UpdateLine(bool Checkpoint, string? ReinstallBelow, string? Setup, int? RequiresDotnet)
{
    /// <summary>The lowest SDK major that installs the tool: its pointer package is format 2, which SDK 10 introduced.</summary>
    public const int MinimumSdkMajor = 10;

    /// <summary>The lowest SDK major that installs this package.</summary>
    public int RequiredSdkMajor => RequiresDotnet ?? MinimumSdkMajor;

    public static UpdateLine Parse(string? description)
    {
        var (checkpoint, reinstallBelow, setup, requiresDotnet) = (false, default(string), default(string), default(int?));
        foreach (var line in (description ?? "").Split('\n'))
        {
            if (!line.StartsWith("update:", StringComparison.Ordinal))
                continue;
            foreach (var word in line["update:".Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (word == "checkpoint")
                    checkpoint = true;
                else if (Value(word, "reinstall-below=") is { } version)
                    reinstallBelow = version;
                else if (Value(word, "setup=") is { } url)
                    setup = url;
                else if (Value(word, "requires-dotnet=") is { } major && int.TryParse(major, out var number) && number > 0)
                    requiresDotnet = number;
            }
            // The first update line counts.
            break;
        }
        return new(checkpoint, reinstallBelow, setup, requiresDotnet);

        static string? Value(string word, string key) => word.StartsWith(key, StringComparison.Ordinal) && word.Length > key.Length ? word[key.Length..] : null;
    }
}
