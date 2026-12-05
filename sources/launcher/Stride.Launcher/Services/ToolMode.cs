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
/// <param name="RidPackage">
/// The package that <c>dotnet tool</c> chose for this machine, in lower case as its folder in the store names it, such as
/// <c>stride.launcher.linux-x64</c>; null when the path ends before it.
/// </param>
internal sealed record ToolMode(string ToolsDirectory, string PackageDirectory, string Version, string? RidPackage = null)
{
    /// <summary>The tool this launcher runs as; null for the launcher the setup installs, and for a build.</summary>
    public static ToolMode? Current { get; } = Parse(Environment.ProcessPath);

    /// <summary>
    /// The command that <c>dotnet tool</c> writes for the installed version, a <c>.cmd</c> file on Windows. It starts the
    /// version that is installed when it runs, so it is how a script starts the launcher after an update.
    /// </summary>
    public string CommandPath => Path.Combine(ToolsDirectory, ToolShim.LauncherCommand + (OperatingSystem.IsWindows() ? ".cmd" : ""));

    /// <summary>The folder given to <c>dotnet tool</c> with <c>--tool-path</c>, or null for a global tool.</summary>
    public string? ToolPath => ToolPathFor(ToolShim.ToolsDirectory());

    /// <summary>The <see cref="ToolPath"/> when the global tools are in <paramref name="globalToolsDirectory"/>.</summary>
    internal string? ToolPathFor(string globalToolsDirectory)
    {
        var tools = Path.GetFullPath(ToolsDirectory);
        var global = Path.GetFullPath(globalToolsDirectory);
        // ToolsDirectory comes from the process path, which the OS resolved, but DOTNET_CLI_HOME or the home can go through a
        // link, such as /tmp to /private/tmp on macOS.
        if (Directory.Exists(tools) && Directory.Exists(global) && WithoutLinks(tools) is { } realTools && WithoutLinks(global) is { } realGlobal)
            (tools, global) = (realTools, realGlobal);
        return string.Equals(tools.TrimEnd(Path.DirectorySeparatorChar), global.TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) ? null : ToolsDirectory;
    }

    /// <summary>
    /// The full path <paramref name="path"/> with the link of each of its parts resolved, not only of the last one, or null when a
    /// part can't be read or the links loop.
    /// </summary>
    static string? WithoutLinks(string path)
    {
        try
        {
            // 40 links, as Linux follows in one path.
            for (var links = 0; links < 40; links++)
            {
                var root = Path.GetPathRoot(path)!;
                var parts = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
                var resolved = root;
                string? next = null;
                for (var i = 0; i < parts.Length; i++)
                {
                    var part = Path.Combine(resolved, parts[i]);
                    if (new DirectoryInfo(part).LinkTarget is { } target)
                    {
                        // A relative target starts from the folder of the link, which has no link left.
                        next = Path.GetFullPath(Path.Combine([Path.GetFullPath(target, resolved), .. parts[(i + 1)..]]));
                        break;
                    }
                    resolved = part;
                }
                if (next == null)
                    return resolved;
                path = next;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    /// <summary>The tool whose store holds <paramref name="executablePath"/>, or null when it is not in a store.</summary>
    internal static ToolMode? Parse(string? executablePath)
    {
        string? child = null;
        string? grandChild = null;
        string? greatGrandChild = null;
        for (var directory = Path.GetDirectoryName(executablePath); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (Path.GetFileName(directory) == ".store" && child != null && grandChild != null && Path.GetDirectoryName(directory) is { Length: > 0 } toolsDirectory)
                return new ToolMode(toolsDirectory, child, Path.GetFileName(grandChild), greatGrandChild != null ? Path.GetFileName(greatGrandChild) : null);
            greatGrandChild = grandChild;
            grandChild = child;
            child = directory;
        }
        return null;
    }
}
