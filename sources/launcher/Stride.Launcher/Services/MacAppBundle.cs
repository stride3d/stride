// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Services;

/// <summary>
/// An application bundle that the launcher writes in <c>~/Applications</c> on macOS. Its executable is the stub of the
/// osx-arm64 tool package (<c>MacAppStub/stride-app-stub.c</c>), which starts the global tool <c>stride-launcher</c> as its child.
/// </summary>
/// <remarks>
/// macOS asks for the Documents permission in the bundle's name, and keeps the answer while the bundle's contents stay the
/// same: the bundle is signed on the machine, and any change makes a new identity. So its contents depend on nothing but
/// <see cref="Version"/>, and a bundle is written only when it is missing or older.
/// </remarks>
internal sealed record MacAppBundle(string Name, string Identifier, string DocumentsUsage)
{
    /// <summary>
    /// The version of the bundle's contents, its <c>CFBundleVersion</c>. Raise it when the stub, the <c>Info.plist</c> or the
    /// icon changes: the older bundles are then written again, and macOS asks once more.
    /// </summary>
    public const int Version = 1;

    /// <summary>The variable that the stub sets for the tool, to the identifier of its bundle.</summary>
    public const string Variable = "STRIDE_APP_BUNDLE";

    public const string LauncherIdentifier = "com.stride3d.launcher";

    /// <summary>The stub, next to the launcher in the tool package, and the executable of each bundle.</summary>
    const string StubFileName = "stride-app-stub";

    const string IconName = "AppIcon";

    public static MacAppBundle Launcher { get; } = new("Stride Launcher", LauncherIdentifier,
        "Stride Launcher shows your recent projects, which are in the Documents folder by default.");

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string BundlePath => Path.Combine(Home, "Applications", Name + ".app");

    /// <summary>Whether the stub starts <paramref name="tool"/>: it starts the global tool of the home folder, not one of <c>--tool-path</c> or <c>DOTNET_CLI_HOME</c>.</summary>
    public static bool StartsTool(ToolMode tool) => tool.ToolPathFor(Path.Combine(Home, ".dotnet", "tools")) == null;

    // LSUIElement: the stub has no window, and the launcher it starts has the Dock icon.
    internal string InfoPlist() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>CFBundleName</key><string>{Name}</string>
          <key>CFBundleDisplayName</key><string>{Name}</string>
          <key>CFBundleIdentifier</key><string>{Identifier}</string>
          <key>CFBundleVersion</key><string>{Version}</string>
          <key>CFBundleExecutable</key><string>{StubFileName}</string>
          <key>CFBundleIconFile</key><string>{IconName}</string>
          <key>CFBundlePackageType</key><string>APPL</string>
          <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
          <key>LSUIElement</key><true/>
          <key>NSDocumentsFolderUsageDescription</key><string>{DocumentsUsage}</string>
        </dict>
        </plist>

        """.ReplaceLineEndings("\n");

    /// <summary>
    /// The <c>CFBundleVersion</c> of the bundle at <paramref name="bundle"/>; 0 when no bundle is there, or one without it, as
    /// those whose executable was a script.
    /// </summary>
    internal static int InstalledVersion(string bundle)
    {
        var plist = Path.Combine(bundle, "Contents", "Info.plist");
        try
        {
            if (!File.Exists(plist))
                return 0;
            using var reader = XmlReader.Create(plist, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            var entries = XDocument.Load(reader).Root?.Element("dict")?.Elements().ToList() ?? [];
            var key = entries.FindIndex(e => e.Name == "key" && e.Value == "CFBundleVersion");
            return key >= 0 && key + 1 < entries.Count && int.TryParse(entries[key + 1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Writes the bundle when it is missing or older than <see cref="Version"/>, with the stub that comes with this launcher.
    /// Returns whether a bundle of this version or a newer one is there; why not is in <paramref name="log"/>.
    /// </summary>
    [SupportedOSPlatform("macos")]
    bool Update(StrideLog log)
    {
        var stub = Path.Combine(Program.GetExecutableDirectory(), StubFileName);
        if (!File.Exists(stub))
        {
            log.Write($"No {stub}: no bundle for {Name}.");
            return false;
        }
        try
        {
            return Update(BundlePath, () => File.ReadAllBytes(stub), Icns, folder => Sign(folder, log), log);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log.Write($"Could not write {BundlePath}: {e.Message}");
            return false;
        }

        static byte[] Icns() => DesktopEntry.IconPng() is { } png ? DesktopEntry.Icns(png) : throw new InvalidDataException("The launcher icon has no PNG image.");
    }

    /// <summary>
    /// Writes the bundle at <paramref name="bundle"/> when it is missing or older than <see cref="Version"/>: in a folder next
    /// to it, signed by <paramref name="sign"/>, then moved in its place. A failed signature leaves the bundle as it was.
    /// </summary>
    internal bool Update(string bundle, Func<byte[]> stub, Func<byte[]> icns, Func<string, bool> sign, StrideLog log)
    {
        if (InstalledVersion(bundle) >= Version && File.Exists(Path.Combine(bundle, "Contents", "MacOS", StubFileName)))
            return true;

        // Hidden in ~/Applications while they are there.
        var parent = Path.GetDirectoryName(bundle)!;
        var staging = Path.Combine(parent, "." + Path.GetFileName(bundle) + ".new");
        var old = Path.Combine(parent, "." + Path.GetFileName(bundle) + ".old");
        DeleteFolder(staging);
        DeleteFolder(old);
        var contents = Path.Combine(staging, "Contents");
        Directory.CreateDirectory(Path.Combine(contents, "MacOS"));
        Directory.CreateDirectory(Path.Combine(contents, "Resources"));
        File.WriteAllText(Path.Combine(contents, "Info.plist"), InfoPlist(), new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(contents, "Resources", IconName + ".icns"), icns());
        // Its bytes, not a copy of the file, which could bring extended attributes that codesign refuses.
        var executable = Path.Combine(contents, "MacOS", StubFileName);
        File.WriteAllBytes(executable, stub());
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        if (!sign(staging))
        {
            DeleteFolder(staging);
            return false;
        }

        // Moved away, not changed: a stub that runs from the old bundle keeps its files.
        if (Directory.Exists(bundle))
            Directory.Move(bundle, old);
        try
        {
            Directory.Move(staging, bundle);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (Directory.Exists(old))
                Directory.Move(old, bundle);
            throw;
        }
        DeleteFolder(old);
        log.Write($"Wrote {bundle}, version {Version}.");
        return true;
    }

    /// <summary>
    /// Brings the bundle up to date for <paramref name="tool"/>, then, when this process runs outside it, as from Terminal,
    /// starts a new instance of it with <paramref name="arguments"/>: the tool then runs under the bundle's permission, not the
    /// terminal's. Returns whether the bundle started, which leaves this process nothing to do. Otherwise, as when <c>open</c>
    /// fails without a GUI session (SSH), the tool runs on in this process.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public bool UpdateAndHandOff(ToolMode tool, IReadOnlyList<string> arguments, StrideLog log)
    {
        if (!StartsTool(tool))
        {
            log.Write($"No {BundlePath} for {tool.CommandPath}: its stub starts only the global tool of the home folder.");
            return false;
        }
        if (!Update(log) || Environment.GetEnvironmentVariable(Variable) != null)
            return false;
        var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, RedirectStandardError = true };
        foreach (var argument in OpenArguments(BundlePath, arguments))
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("open did not start.");
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0)
            {
                log.Write($"Started again in {BundlePath}.");
                return true;
            }
            log.Write($"open {BundlePath} ended with {process.ExitCode}, so the launcher runs outside it: {error.Trim()}");
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            log.Write($"Could not run open: {e.Message}");
        }
        return false;
    }

    /// <summary>The arguments of <c>/usr/bin/open</c> that start a new instance of <paramref name="bundle"/> with <paramref name="arguments"/>.</summary>
    internal static IReadOnlyList<string> OpenArguments(string bundle, IReadOnlyList<string> arguments)
        => arguments.Count == 0 ? ["-n", bundle] : ["-n", bundle, "--args", .. arguments];

    /// <summary>Signs <paramref name="bundle"/> ad hoc, with the hardened runtime, which ignores the <c>DYLD_</c> variables.</summary>
    [SupportedOSPlatform("macos")]
    static bool Sign(string bundle, StrideLog log)
    {
        var start = new ProcessStartInfo("/usr/bin/codesign") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "--force", "--sign", "-", "--options", "runtime", bundle })
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("codesign did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0)
                return true;
            log.Write($"codesign {bundle} ended with {process.ExitCode}: {output.Result}{error}".TrimEnd());
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            log.Write($"Could not run codesign: {e.Message}");
        }
        return false;
    }

    static void DeleteFolder(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
