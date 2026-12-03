// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Buffers.Binary;
using System.Text;
using Avalonia.Platform;
using Stride.Core.Presentation.Avalonia.Windows;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Services;

/// <summary>
/// The menu entry of the launcher tool on Linux, which starts its command with the .NET the launcher runs on. It is written at
/// each start, when it changed. On macOS the entry is the bundle <see cref="MacAppBundle.Launcher"/>, and on Windows the
/// bootstrapper's setup makes it (<see cref="BootstrapperSetup"/>).
/// </summary>
internal static class DesktopEntry
{
    const string Name = "Stride Launcher";
    const string FileName = "stride-launcher";

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Writes the entry; a failure only goes to <paramref name="log"/>.</summary>
    public static void Register(ToolMode tool, DotNetInstall dotnet, StrideLog log)
    {
        try
        {
            RegisterLinux(tool, dotnet, IconPng(), log);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write($"Could not write the menu entry: {e.Message}");
        }
    }

    static void RegisterLinux(ToolMode tool, DotNetInstall dotnet, byte[]? icon, StrideLog log)
    {
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } dataHome ? dataHome : Path.Combine(Home, ".local", "share");
        var iconPath = Path.Combine(data, "icons", "hicolor", "256x256", "apps", FileName + ".png");
        if (icon != null)
            WriteIfChanged(iconPath, icon, log);
        var entry = LinuxDesktopFile(tool.CommandPath, dotnet.RootVariables(), icon != null ? iconPath : null);
        WriteIfChanged(Path.Combine(data, "applications", FileName + ".desktop"), Encoding.UTF8.GetBytes(entry), log);
    }

    /// <summary>
    /// A <c>.desktop</c> file that starts <paramref name="command"/> with <paramref name="variables"/>. Menus hide it once the
    /// command is gone (<c>TryExec</c>): <c>dotnet tool uninstall</c> runs no code of the tool that could remove it.
    /// </summary>
    internal static string LinuxDesktopFile(string command, IEnumerable<KeyValuePair<string, string>> variables, string? iconPath)
    {
        var exec = new StringBuilder("env");
        foreach (var (name, value) in variables)
            exec.Append(' ').Append(ExecArgument($"{name}={value}"));
        exec.Append(' ').Append(ExecArgument(command));
        var entry = new StringBuilder()
            .Append("[Desktop Entry]\n")
            .Append("Type=Application\n")
            .Append("Name=").Append(Name).Append('\n')
            .Append("Comment=Install Stride versions and start Game Studio\n")
            .Append("TryExec=").Append(StringValue(command)).Append('\n')
            .Append("Exec=").Append(exec).Append('\n');
        if (iconPath != null)
            entry.Append("Icon=").Append(StringValue(iconPath)).Append('\n');
        return entry
            .Append("Terminal=false\n")
            .Append("Categories=Development;\n")
            // The X11 window class Avalonia gives the windows, the name of the entry assembly: GNOME links the windows to the entry by it.
            .Append("StartupWMClass=").Append(typeof(DesktopEntry).Assembly.GetName().Name).Append('\n')
            .ToString();
    }

    /// <summary>
    /// <paramref name="value"/> as one argument of the <c>Exec</c> key: quoted, with <c>"</c>, <c>`</c>, <c>$</c> and <c>\</c>
    /// escaped by a backslash; then, as in every string value, each backslash doubled, and each <c>%</c>, which starts a field code, doubled.
    /// </summary>
    internal static string ExecArgument(string value)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in value)
        {
            if (c is '"' or '`' or '$' or '\\')
                quoted.Append('\\');
            quoted.Append(c);
        }
        return StringValue(quoted.Append('"').ToString()).Replace("%", "%%", StringComparison.Ordinal);
    }

    /// <summary><paramref name="value"/> as a string value of a <c>.desktop</c> file: each backslash doubled.</summary>
    static string StringValue(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    /// <summary>The largest PNG image of the launcher icon.</summary>
    public static byte[]? IconPng()
    {
        // A loader of its own, not AssetLoader: the macOS hand-off reads the icon before Avalonia starts.
        using var stream = new StandardAssetLoader().Open(new Uri("avares://Stride.Launcher/Assets/Launcher.ico"));
        return MacDockIcon.LargestPng(stream);
    }

    /// <summary>An <c>.icns</c> file of one 256-pixel PNG image (type <c>ic08</c>).</summary>
    internal static byte[] Icns(byte[] png)
    {
        var icns = new byte[16 + png.Length];
        "icns"u8.CopyTo(icns);
        BinaryPrimitives.WriteInt32BigEndian(icns.AsSpan(4), icns.Length);
        "ic08"u8.CopyTo(icns.AsSpan(8));
        BinaryPrimitives.WriteInt32BigEndian(icns.AsSpan(12), 8 + png.Length);
        png.CopyTo(icns, 16);
        return icns;
    }

    static void WriteIfChanged(string path, byte[] content, StrideLog log)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        log.Write($"Wrote {path}.");
    }
}
