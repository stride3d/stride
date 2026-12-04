// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;

// Shared by source between the launcher, which writes its own bundle, and Game Studio, which writes its own.
namespace Stride;

/// <summary>
/// An application bundle in <c>~/Applications</c> on macOS, whose executable is the native stub
/// <c>MacAppStub/stride-app-stub.c</c>: the stub of the launcher's bundle starts the global tool <c>stride-launcher</c>, the
/// stub of Game Studio's bundle runs the requests of <see cref="MacBundleStart"/>.
/// </summary>
/// <remarks>
/// macOS asks for the Documents permission in the bundle's name, and keeps the answer while the bundle's contents stay the
/// same: the bundle is signed on the machine, and any change makes a new identity. So its contents depend on nothing but
/// <see cref="Version"/>, and a bundle is written only when it is missing or older.
/// </remarks>
/// <param name="Version">
/// The version of the bundle's contents, its <c>CFBundleVersion</c>. Raise it when the stub, the <c>Info.plist</c> or the icon
/// changes in a way the bundle needs: the older bundles are then written again, and macOS asks once more.
/// </param>
/// <param name="Program">Where the program that the bundle starts is installed, for the note in the bundle.</param>
internal sealed record MacAppBundle(string Name, string Identifier, int Version, string DocumentsUsage, string Program)
{
    /// <summary>The executable of each bundle.</summary>
    public const string StubFileName = "stride-app-stub";

    const string IconName = "AppIcon";

    /// <summary>How long a process waits for another one that writes the same bundle.</summary>
    static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    /// <summary>What <see cref="Remove(string, Action{string})"/> writes in a lock file it deleted: a lock file is otherwise empty.</summary>
    const byte DeletedLockMark = 1;

    /// <summary>The bundle that Game Studio runs in, whichever version, so that the Dock shows its name and macOS asks for the Documents folder in its name.</summary>
    public static MacAppBundle GameStudio { get; } = new(MacBundleStart.GameStudioName, "com.stride3d.gamestudio", 2,
        "Stride Game Studio opens your projects, which are in the Documents folder by default.",
        "the NuGet package Stride.GameStudio.Avalonia.Desktop (in ~/.nuget/packages), which Stride Launcher and the stride command install and uninstall");

    public string BundlePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", Name + ".app");

    /// <summary>What the bundle is for: Finder shows it as an app, but the program is elsewhere.</summary>
    internal string Note => $"This app only gives {Name} its name in the Dock and its permission for the Documents folder. {Name} itself is {Program}.";

    /// <summary>The <c>README.txt</c> in the bundle's resources, for those who look inside it.</summary>
    internal string ReadMe() => $"""
        {Note}

        If you delete this app, {Name} writes it again when it starts, and macOS asks again for the Documents folder.

        """.ReplaceLineEndings("\n");

    // LSUIElement: the stub has no window, and the process it starts has the Dock icon.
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
          <key>CFBundleGetInfoString</key><string>{Note}</string>
          <key>CFBundlePackageType</key><string>APPL</string>
          <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
          <key>LSUIElement</key><true/>
          <key>NSDocumentsFolderUsageDescription</key><string>{DocumentsUsage}</string>
        </dict>
        </plist>

        """.ReplaceLineEndings("\n");

    /// <summary>Whether a bundle of this version or a newer one is at <see cref="BundlePath"/>.</summary>
    public bool IsUpToDate() => IsUpToDate(BundlePath);

    bool IsUpToDate(string bundle) => MacBundleStart.InstalledVersion(bundle) >= Version && File.Exists(Path.Combine(bundle, "Contents", "MacOS", StubFileName));

    /// <summary>
    /// Writes the bundle when it is missing or older than <see cref="Version"/>, with the stub at <paramref name="stub"/> and
    /// the PNG image that <paramref name="iconPng"/> gives. Returns whether a bundle of this version or a newer one is there;
    /// why not is in <paramref name="log"/>.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public bool Update(string stub, Func<byte[]> iconPng, Action<string> log)
    {
        if (IsUpToDate())
            return true;
        if (!File.Exists(stub))
        {
            log($"No {stub}: no bundle for {Name}.");
            return false;
        }
        try
        {
            return Update(BundlePath, () => File.ReadAllBytes(stub), () => Icns(iconPng()), folder => Sign(folder, log), log);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or TimeoutException)
        {
            log($"Could not write {BundlePath}: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Writes the bundle at <paramref name="bundle"/> when it is missing or older than <see cref="Version"/>: in a folder next
    /// to it, signed by <paramref name="sign"/>, then moved in its place. A failed signature leaves the bundle as it was. Several
    /// processes can start at once, so one writes while the others wait, then find the bundle up to date.
    /// </summary>
    internal bool Update(string bundle, Func<byte[]> stub, Func<byte[]> icns, Func<string, bool> sign, Action<string> log)
    {
        var hidden = Hidden(bundle);
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
        using var writing = Lock(hidden + ".lock");
        if (IsUpToDate(bundle))
            return true;

        var staging = hidden + ".new";
        var old = hidden + ".old";
        DeleteFolder(staging);
        DeleteFolder(old);
        var contents = Path.Combine(staging, "Contents");
        Directory.CreateDirectory(Path.Combine(contents, "MacOS"));
        Directory.CreateDirectory(Path.Combine(contents, "Resources"));
        File.WriteAllText(Path.Combine(contents, "Info.plist"), InfoPlist(), new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(contents, "Resources", IconName + ".icns"), icns());
        File.WriteAllText(Path.Combine(contents, "Resources", "README.txt"), ReadMe(), new UTF8Encoding(false));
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
        log($"Wrote {bundle}, version {Version}.");
        return true;
    }

    /// <summary>Deletes the bundle, once no version of the program it starts is installed; why it could not is in <paramref name="log"/>.</summary>
    public void Remove(Action<string> log)
    {
        try
        {
            Remove(BundlePath, log);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException)
        {
            log($"Could not delete {BundlePath}: {e.Message}");
        }
    }

    /// <summary>Deletes the bundle at <paramref name="bundle"/>, and what writing it leaves next to it, when no other process writes it.</summary>
    internal static void Remove(string bundle, Action<string> log)
    {
        if (!Directory.Exists(bundle))
            return;
        var hidden = Hidden(bundle);
        var lockPath = hidden + ".lock";
        using (var locked = Lock(lockPath))
        {
            DeleteFolder(bundle);
            DeleteFolder(hidden + ".new");
            DeleteFolder(hidden + ".old");
            // Deleted while it is locked, then marked for a process that opened it before: that one opens the path again.
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(lockPath);
                locked.WriteByte(DeletedLockMark);
                locked.Flush();
            }
        }
        // Windows can't delete an open file, and its locks keep the other processes from opening it until then.
        if (OperatingSystem.IsWindows())
            File.Delete(lockPath);
        log($"Deleted {bundle}.");
    }

    /// <summary>The start of the names that writing <paramref name="bundle"/> uses next to it, hidden in <c>~/Applications</c>.</summary>
    static string Hidden(string bundle) => Path.Combine(Path.GetDirectoryName(bundle)!, "." + Path.GetFileName(bundle));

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

    /// <summary>
    /// Opens <paramref name="path"/> for this process alone, waiting while another one has it. On macOS and Linux, .NET takes
    /// an advisory lock (<c>flock</c>) for <see cref="FileShare.None"/>, which the system drops when the process ends.
    /// </summary>
    static FileStream Lock(string path)
    {
        var timeout = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (stream.Length == 0)
                    return stream;
                // Deleted by Remove after this process opened it: the others lock the file now at the path.
                stream.Dispose();
            }
            catch (IOException) when (timeout.Elapsed < LockTimeout)
            {
                Thread.Sleep(100);
            }
            catch (IOException e)
            {
                throw new TimeoutException($"{path} stayed locked for {LockTimeout.TotalSeconds:0} s.", e);
            }
        }
    }

    /// <summary>Signs <paramref name="bundle"/> ad hoc, with the hardened runtime, which ignores the <c>DYLD_</c> variables.</summary>
    [SupportedOSPlatform("macos")]
    static bool Sign(string bundle, Action<string> log)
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
            log($"codesign {bundle} ended with {process.ExitCode}: {output.Result}{error}".TrimEnd());
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            log($"Could not run codesign: {e.Message}");
        }
        return false;
    }

    static void DeleteFolder(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
