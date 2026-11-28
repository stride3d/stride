// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.DotNetEnvironment;

namespace Stride.Launcher.Services;

/// <summary>
/// The launcher as a global .NET tool, which runs from the store of the tools:
/// <c>&lt;tools&gt;/.store/&lt;id&gt;/&lt;version&gt;/&lt;id&gt;.&lt;rid&gt;/&lt;version&gt;/tools/&lt;tfm&gt;/&lt;rid&gt;/</c>.
/// </summary>
/// <param name="ToolsDirectory">The folder of the global tools, with the command of each one.</param>
/// <param name="PackageDirectory">The folder of the tool in the store, with each installed version.</param>
/// <param name="Version">The installed version, as its folder in the store names it.</param>
internal sealed record ToolMode(string ToolsDirectory, string PackageDirectory, string Version)
{
    /// <summary>The tool this launcher runs as; null for the launcher the setup installs, and for a build.</summary>
    public static ToolMode? Current { get; } = Parse(Environment.ProcessPath);

    /// <summary>
    /// The command that <c>dotnet tool</c> writes for the installed version, a <c>.cmd</c> file on Windows. It starts the
    /// version that is installed when it runs, so it is how a script starts the launcher after an update.
    /// </summary>
    public string CommandPath => Path.Combine(ToolsDirectory, ToolShim.LauncherCommand + (OperatingSystem.IsWindows() ? ".cmd" : ""));

    /// <summary>The folder given to <c>dotnet tool</c> with <c>--tool-path</c>, or null for a global tool.</summary>
    public string? ToolPath
        => string.Equals(Path.GetFullPath(ToolsDirectory).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(ToolShim.ToolsDirectory()).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) ? null : ToolsDirectory;

    /// <summary>The tool whose store holds <paramref name="executablePath"/>, or null when it is not in a store.</summary>
    internal static ToolMode? Parse(string? executablePath)
    {
        string? child = null;
        string? grandChild = null;
        for (var directory = Path.GetDirectoryName(executablePath); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (Path.GetFileName(directory) == ".store" && child != null && grandChild != null && Path.GetDirectoryName(directory) is { Length: > 0 } toolsDirectory)
                return new ToolMode(toolsDirectory, child, Path.GetFileName(grandChild));
            grandChild = child;
            child = directory;
        }
        return null;
    }
}
