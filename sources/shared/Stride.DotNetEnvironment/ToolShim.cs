// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;

namespace Stride.DotNetEnvironment;

internal enum ShimState { NoShim, Unrecognized, ExecutableMissing, Found }

/// <summary>What <see cref="ToolShim.Find(string, string?)"/> found: the shim, and the store executable it points to when it could read one.</summary>
internal sealed record ShimLookup(ShimState State, string ShimPath, string? ExecutablePath);

/// <summary>
/// The command of a RID-specific global tool, which gives the store executable of the installed version. On Windows it is a
/// command file, <c>&lt;tools&gt;\&lt;command&gt;.cmd</c>: <c>@echo off</c>, then
/// <c>"%~dp0.store\&lt;id&gt;\&lt;version&gt;\…\tools\&lt;tfm&gt;\&lt;rid&gt;\&lt;exe&gt;" %*</c>. Started from outside a
/// console, it opens a console window, so the store executable is started instead; the TFM in its path is the one the SDK
/// chose. On Linux and macOS it is <c>&lt;tools&gt;/&lt;command&gt;</c>, a link to the store executable.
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
        => Find(command, toolsDirectory ?? ToolsDirectory(), OperatingSystem.IsWindows());

    internal static ShimLookup Find(string command, string toolsDirectory, bool windows)
        => windows ? FindCommandFile(command, toolsDirectory) : FindLink(command, toolsDirectory);

    static ShimLookup FindCommandFile(string command, string toolsDirectory)
    {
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

    static ShimLookup FindLink(string command, string toolsDirectory)
    {
        var shim = Path.Combine(toolsDirectory, command);
        try
        {
            var file = new FileInfo(shim);
            // A file and not a link: the apphost of a DLL that a tool of one RID doesn't have, which the SDK on Linux writes
            // there when an update fails.
            if (file.LinkTarget == null)
                return new ShimLookup(file.Exists ? ShimState.Unrecognized : ShimState.NoShim, shim, null);
            var executable = file.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            return new ShimLookup(executable != null && File.Exists(executable) ? ShimState.Found : ShimState.ExecutableMissing, shim, executable);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ShimLookup(ShimState.Unrecognized, shim, null);
        }
    }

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

    /// <summary>A .NET that runs the tool's executable, or null when none does.</summary>
    public static DotNetInstall? FindRuntime(string executable, StrideLog? log = null)
    {
        var major = TargetFrameworkMajor(executable) ?? UpdateLine.MinimumSdkMajor;
        var search = DotNetInstall.Find(x => x.CanRun(major));
        LogSkipped(search, log);
        log?.Write(search.Install != null ? $".NET for {executable}: {search.Install}." : $"No .NET {major} or later runs {executable}.");
        return search.Install;
    }

    /// <summary>Writes why each dotnet that <paramref name="search"/> passed over was skipped.</summary>
    public static void LogSkipped(DotNetSearch search, StrideLog? log)
    {
        foreach (var skipped in search.Skipped)
            log?.Write($"Skipped {skipped}");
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
