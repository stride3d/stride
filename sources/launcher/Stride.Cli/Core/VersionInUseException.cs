// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using Stride.Core;

namespace Stride.Cli.Core;

/// <summary>Thrown when a Stride version can't be uninstalled because programs run from its packages.</summary>
public sealed class VersionInUseException(PackageVersion version, IReadOnlyList<string> programs)
    : InvalidOperationException($"Can't uninstall Stride {version}: these programs still run from it:{ListOf(programs)}{Environment.NewLine}Close them and try again.")
{
    /// <summary>The version that was not uninstalled.</summary>
    public PackageVersion Version { get; } = version;

    /// <summary>The programs running from the version's packages, as listed in the message.</summary>
    public IReadOnlyList<string> Programs { get; } = programs;

    /// <summary>The programs, one per line.</summary>
    public static string ListOf(IEnumerable<string> programs) => string.Concat(programs.Select(program => $"{Environment.NewLine} - {program}"));
}
