// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Text;
using Avalonia.Platform;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Services;

/// <summary>
/// The menu entry of the launcher tool on Linux and macOS, which starts its command with the .NET the launcher runs on. It
/// is written at each start, when it changed. On Windows the bootstrapper's setup makes the entry (<see cref="BootstrapperSetup"/>).
/// </summary>
internal static class DesktopEntry
{
    public const string MacBundleIdentifier = "com.stride3d.launcher";

    /// <summary>
    /// The <c>Info.plist</c> key of a bundle whose executable is a script. A script has no architecture, so LaunchServices
    /// would take the bundle for x86_64, and refuse it (-10669) on a Mac without Rosetta.
    /// </summary>
    internal const string MacArm64Key = "<key>LSArchitecturePriority</key><array><string>arm64</string></array>";

    const string Name = "Stride Launcher";
    const string FileName = "stride-launcher";

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The application of the macOS entry.</summary>
    public static string MacBundlePath => Path.Combine(Home, "Applications", Name + ".app");

    /// <summary>Writes the entry of this OS; a failure only goes to <paramref name="log"/>.</summary>
    public static void Register(ToolMode tool, DotNetInstall dotnet, StrideLog log)
    {
        try
        {
            var icon = IconPng();
            if (OperatingSystem.IsMacOS())
                RegisterMac(tool, dotnet, icon, log);
            else if (OperatingSystem.IsLinux())
                RegisterLinux(tool, dotnet, icon, log);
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

    [SupportedOSPlatform("macos")]
    static void RegisterMac(ToolMode tool, DotNetInstall dotnet, byte[]? icon, StrideLog log)
    {
        var contents = Path.Combine(MacBundlePath, "Contents");
        WriteIfChanged(Path.Combine(contents, "Info.plist"), Encoding.UTF8.GetBytes(MacInfoPlist(icon != null)), log);
        if (icon != null)
            WriteIfChanged(Path.Combine(contents, "Resources", FileName + ".icns"), Icns(icon), log);
        var executable = Path.Combine(contents, "MacOS", FileName);
        if (WriteIfChanged(executable, Encoding.UTF8.GetBytes(MacExecutable(tool.CommandPath, dotnet.RootVariables(), MacBundlePath)), log))
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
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

    internal static string MacInfoPlist(bool hasIcon) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>CFBundleName</key><string>{Name}</string>
          <key>CFBundleDisplayName</key><string>{Name}</string>
          <key>CFBundleIdentifier</key><string>{MacBundleIdentifier}</string>
          <key>CFBundleExecutable</key><string>{FileName}</string>
          <key>CFBundlePackageType</key><string>APPL</string>
          <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
          {MacArm64Key}
          <key>NSHighResolutionCapable</key><true/>{(hasIcon ? $"\n  <key>CFBundleIconFile</key><string>{FileName}</string>" : "")}
        </dict>
        </plist>

        """.ReplaceLineEndings("\n");

    /// <summary>
    /// The executable of the macOS bundle: the command of the tool, with the variables that point it at its .NET. Once the
    /// command is gone, it removes <paramref name="bundle"/> and says why: <c>dotnet tool uninstall</c> runs no code of the tool.
    /// </summary>
    internal static string MacExecutable(string command, IEnumerable<KeyValuePair<string, string>> variables, string bundle)
    {
        var script = new StringBuilder("#!/bin/sh\n")
            .Append("if [ ! -x ").Append(ToolUpdateScript.ShellQuote(command)).Append(" ]; then\n")
            .Append("  rm -rf ").Append(ToolUpdateScript.ShellQuote(bundle)).Append('\n')
            // The texts as arguments of the script, which needs no AppleScript quoting.
            .Append("  osascript -e 'on run argv' -e 'display alert (item 1 of argv) message (item 2 of argv) as warning' -e 'end run' ")
            .Append(ToolUpdateScript.ShellQuote($"{Name} is no longer installed")).Append(' ')
            .Append(ToolUpdateScript.ShellQuote($"The command {command} is gone, so this entry was removed. To install the launcher again, run: dotnet tool install -g Stride.Launcher"))
            .Append(" >/dev/null 2>&1\n")
            .Append("  exit 1\n")
            .Append("fi\n");
        foreach (var (name, value) in variables)
            script.Append("export ").Append(name).Append('=').Append(ToolUpdateScript.ShellQuote(value)).Append('\n');
        return script.Append("exec ").Append(ToolUpdateScript.ShellQuote(command)).Append(" \"$@\"\n").ToString();
    }

    /// <summary>The largest PNG image of the launcher icon.</summary>
    public static byte[]? IconPng()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Stride.Launcher/Assets/Launcher.ico"));
        return LargestPng(stream);
    }

    /// <summary>The largest PNG image of an <c>.ico</c> file, or null when it has none: its 256-pixel image is usually one.</summary>
    internal static byte[]? LargestPng(Stream ico)
    {
        using var memory = new MemoryStream();
        ico.CopyTo(memory);
        var data = memory.GetBuffer().AsSpan(0, (int)memory.Length);
        if (data.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) != 1)
            return null;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        byte[]? largest = null;
        var largestWidth = 0;
        for (var i = 0; i < count && 6 + 16 * (i + 1) <= data.Length; i++)
        {
            var entry = data.Slice(6 + 16 * i, 16);
            // 0 stands for 256.
            var width = entry[0] == 0 ? 256 : entry[0];
            var size = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
            var offset = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
            if (width <= largestWidth || size < 8 || offset < 0 || offset > data.Length - size)
                continue;
            var image = data.Slice(offset, size);
            if (image.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
            {
                largest = image.ToArray();
                largestWidth = width;
            }
        }
        return largest;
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

    static bool WriteIfChanged(string path, byte[] content, StrideLog log)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
            return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        log.Write($"Wrote {path}.");
        return true;
    }
}
