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

    /// <summary>The number of steps of a start: looking for the release, the SDK, removing and installing the tool, starting it.</summary>
    public static int StepCount(bool installsSdk, bool installsTool, bool removesTool)
        => 1 + (installsSdk ? 1 : 0) + (installsTool ? (removesTool ? 2 : 1) : 0) + 1;

    /// <summary>The text of a progress dialog for step <paramref name="step"/> of <paramref name="total"/>; a single step has no number.</summary>
    public static string StepText(int step, int total, string description) => total > 1 ? $"Step {step} of {total}: {description}" : description;

    /// <summary>The exit code as a number and as the HRESULT it often is (<c>0x80008096</c> from the apphost, <c>0xE0434352</c> for a crash).</summary>
    public static string FormatExitCode(int exitCode) => exitCode < 0 ? $"{exitCode} (0x{exitCode:X8})" : exitCode.ToString();
}
