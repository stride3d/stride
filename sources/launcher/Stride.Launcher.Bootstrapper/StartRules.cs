// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Stride.DotNetEnvironment;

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

    /// <summary>
    /// The .NET major of the tool's executable, from the TFM folder of its path in the store (<c>…\tools\net10.0\win-x64\Stride.Launcher.exe</c>),
    /// or null when the path has none.
    /// </summary>
    public static int? TargetFrameworkMajor(string executablePath)
    {
        for (var directory = Path.GetDirectoryName(executablePath); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            var name = Path.GetFileName(directory);
            var dot = name.IndexOf('.');
            if (name.StartsWith("net", StringComparison.OrdinalIgnoreCase) && dot > 3 && int.TryParse(name.AsSpan(3, dot - 3), out var major) && int.TryParse(name.AsSpan(dot + 1), out _))
                return major;
        }
        return null;
    }

    /// <summary>Whether <paramref name="dotnet"/> runs a tool built for .NET <paramref name="major"/>: the launcher rolls forward to a newer major.</summary>
    public static bool CanRun(DotNetInstall dotnet, int major) => dotnet.Majors().Any(x => x >= major);

    /// <summary>
    /// Whether <paramref name="dotnet"/> runs <c>dotnet tool</c> for a package that needs the SDK <paramref name="major"/>: a
    /// release SDK, since the global.json of <see cref="DotNetTool"/> takes no preview.
    /// </summary>
    public static bool HasUsableSdk(DotNetInstall dotnet, int major) => dotnet.Sdks.Any(x => x.Major >= major && x.Prerelease.Length == 0);

    /// <summary>The exit code as a number and as the HRESULT it often is (<c>0x80008096</c> from the apphost, <c>0xE0434352</c> for a crash).</summary>
    public static string FormatExitCode(int exitCode) => exitCode < 0 ? $"{exitCode} (0x{exitCode:X8})" : exitCode.ToString();
}
