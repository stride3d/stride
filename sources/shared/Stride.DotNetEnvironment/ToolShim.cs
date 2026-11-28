// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;

namespace Stride.DotNetEnvironment;

internal enum ShimState { NoShim, Unrecognized, ExecutableMissing, Found }

/// <summary>What <see cref="ToolShim.Find"/> found: the shim, and the store executable it points to when it could read one.</summary>
internal sealed record ShimLookup(ShimState State, string ShimPath, string? ExecutablePath);

/// <summary>
/// The command file of a RID-specific global tool on Windows, <c>&lt;tools&gt;\&lt;command&gt;.cmd</c>:
/// <c>@echo off</c>, then <c>"%~dp0.store\&lt;id&gt;\&lt;version&gt;\…\tools\&lt;tfm&gt;\&lt;rid&gt;\&lt;exe&gt;" %*</c>.
/// It is where the store executable of the installed version is: started from outside a console, the shim itself
/// opens a console window, and the TFM in the path is the one the SDK chose.
/// </summary>
internal static class ToolShim
{
    public const string LauncherPackageId = "Stride.Launcher";

    public const string LauncherCommand = "stride-launcher";

    /// <summary>The folder of the global tools: <c>.dotnet/tools</c> under <c>DOTNET_CLI_HOME</c> when it is set, else under the user's home.</summary>
    public static string ToolsDirectory(Func<string, string?> variable, string home)
        => Path.Combine(variable("DOTNET_CLI_HOME") is { Length: > 0 } cliHome ? cliHome : home, ".dotnet", "tools");

    public static string ToolsDirectory()
        => ToolsDirectory(Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>The store executable of <paramref name="command"/>, read from its shim in <paramref name="toolsDirectory"/> (<see cref="ToolsDirectory()"/> by default).</summary>
    public static ShimLookup Find(string command = LauncherCommand, string? toolsDirectory = null)
    {
        toolsDirectory ??= ToolsDirectory();
        var shim = Path.Combine(toolsDirectory, command + ".cmd");
        string text;
        try
        {
            text = File.ReadAllText(shim);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ShimLookup(ShimState.NoShim, shim, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ShimLookup(ShimState.Unrecognized, shim, null);
        }
        if (ParseTarget(text, toolsDirectory) is not { } executable)
            return new ShimLookup(ShimState.Unrecognized, shim, null);
        return new ShimLookup(File.Exists(executable) ? ShimState.Found : ShimState.ExecutableMissing, shim, executable);
    }

    /// <summary>The full path of the executable a shim starts, or null when the shim is not one that <c>dotnet tool</c> writes.</summary>
    internal static string? ParseTarget(string shimText, string shimDirectory)
    {
        foreach (var rawLine in shimText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.Equals("@echo off", StringComparison.OrdinalIgnoreCase))
                continue;
            // The one command line: "<path>" %*
            const string prefix = "\"%~dp0";
            const string suffix = "\" %*";
            if (!line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith(suffix, StringComparison.Ordinal))
                return null;
            var relative = line[prefix.Length..^suffix.Length];
            // Any other variable or quote would make cmd.exe run something else than the path as written.
            if (relative.Length == 0 || relative.IndexOfAny(['%', '"']) >= 0 || !relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return null;
            return Path.GetFullPath(Path.Combine(shimDirectory, relative));
        }
        return null;
    }
}
