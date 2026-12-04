// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Stride.Launcher.Bootstrapper;

/// <summary>The decisions of the bootstrapper that depend on no process, file or network.</summary>
internal static class StartRules
{
    public const string UninstallArgument = "/uninstall";
    public const string QuietArgument = "/quiet";
    /// <summary>What a 6.x launcher adds when it restarts after swapping its files, here for this bootstrapper.</summary>
    public const string UpdateTargetsArgument = "/UpdateTargets";

    public static bool Has(IEnumerable<string> arguments, string argument) => arguments.Any(x => x.Equals(argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>The arguments the launcher gets: the bootstrapper's own, less <c>/UpdateTargets</c>, which a 6.x launcher adds after swapping its files.</summary>
    public static IReadOnlyList<string> LauncherArguments(IEnumerable<string> arguments)
        => [.. arguments.Where(x => !x.Equals(UpdateTargetsArgument, StringComparison.OrdinalIgnoreCase))];

    /// <summary>The exit code as a number and as the HRESULT it often is (<c>0x80008096</c> from the apphost, <c>0xE0434352</c> for a crash).</summary>
    public static string FormatExitCode(int exitCode) => exitCode < 0 ? $"{exitCode} (0x{exitCode:X8})" : exitCode.ToString();
}
