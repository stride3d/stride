// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Stride.DotNetEnvironment;

/// <summary>A dotnet root: its muxer, shared frameworks and SDKs.</summary>
public sealed class DotNetInstall
{
    public string Root { get; }
    public string MuxerPath { get; }
    /// <summary>Installed versions per shared framework name (Microsoft.NETCore.App, Microsoft.WindowsDesktop.App, …).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<DotNetVersion>> Runtimes { get; }
    public IReadOnlyList<DotNetVersion> Sdks { get; }

    public DotNetInstall(string root, string muxerPath, IReadOnlyDictionary<string, IReadOnlyList<DotNetVersion>> runtimes, IReadOnlyList<DotNetVersion> sdks)
    {
        Root = root;
        MuxerPath = muxerPath;
        Runtimes = runtimes;
        Sdks = sdks;
    }

    static string MuxerName => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    /// <summary>The install this process runs on, else the first one <see cref="Find"/> takes; null when there is none.</summary>
    public static DotNetInstall? Detect() => Current() ?? Find().Install;

    /// <summary>The install this process runs on; null in a process that runs on no shared runtime (NativeAOT, self-contained).</summary>
    public static DotNetInstall? Current()
    {
        // <root>/shared/Microsoft.NETCore.App/<version>/Microsoft.NETCore.App.deps.json
        if (AppContext.GetData("FX_DEPS_FILE") is not string depsFile || depsFile.Length == 0)
            return null;
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(depsFile))));
        return root != null && File.Exists(Path.Combine(root, MuxerName)) ? FromRoot(root) : null;
    }

    /// <summary>
    /// The install an app runs on: one of its apphost's architecture when that is not this process's, as for an x64
    /// editor started from an arm64 launcher; else <see cref="Detect"/>.
    /// </summary>
    public static DotNetInstall? ForApp(string appDllPath)
    {
        var apphost = Path.ChangeExtension(Path.GetFullPath(appDllPath), OperatingSystem.IsWindows() ? ".exe" : null);
        return ReadArchitecture(apphost) is { } architecture && architecture != RuntimeInformation.ProcessArchitecture
            ? Find(architecture: architecture).Install
            : Detect();
    }

    /// <summary>
    /// The first install of <paramref name="architecture"/> (the machine's when null) in <see cref="CandidateDirectories"/>
    /// that <paramref name="fits"/> (the first one at all when null), with the reason each other dotnet found was skipped.
    /// </summary>
    internal static DotNetSearch Find(Func<DotNetInstall, bool>? fits = null, Architecture? architecture = null)
    {
        var wanted = architecture ?? MachineArchitecture();
        var skipped = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var directory in CandidateDirectories(Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), CurrentOS, wanted))
        {
            var muxer = Path.Combine(directory, MuxerName);
            if (!File.Exists(muxer))
                continue;
            if (RealRoot(muxer) is not { } root)
            {
                skipped.Add($"{muxer}: no .NET runtime behind it");
                continue;
            }
            if (!seen.Add(Path.GetFullPath(root)))
                continue;
            if (ReadArchitecture(Path.Combine(root, MuxerName)) is { } found && found != wanted)
            {
                skipped.Add($"{root}: {found}, not {wanted}");
                continue;
            }
            var install = FromRoot(root);
            if (fits == null || fits(install))
                return new DotNetSearch(install, skipped);
            skipped.Add($"{install}: not what is needed");
        }
        return new DotNetSearch(null, skipped);
    }

    internal enum HostOS { Windows, Linux, MacOS }

    static HostOS CurrentOS => OperatingSystem.IsWindows() ? HostOS.Windows : OperatingSystem.IsMacOS() ? HostOS.MacOS : HostOS.Linux;

    /// <summary>
    /// Folders that may hold a dotnet, in the order they are tried: the PATH, as a terminal of the user runs it; the
    /// variables apphosts read, <c>DOTNET_ROOT_&lt;ARCH&gt;</c> first as they do; the per-user folders of the install
    /// scripts; then the folders of the installers and package managers.
    /// </summary>
    internal static IEnumerable<string> CandidateDirectories(Func<string, string?> variable, string home, HostOS os, Architecture architecture)
    {
        var separator = os == HostOS.Windows ? '\\' : '/';
        string Join(string directory, params string[] names) => directory.TrimEnd('/', '\\') + separator + string.Join(separator, names);

        // Windows allows quoted PATH entries.
        foreach (var directory in (variable("PATH") ?? "").Split(os == HostOS.Windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return directory.Trim('"');
        if (variable("DOTNET_ROOT_" + architecture.ToString().ToUpperInvariant()) is { Length: > 0 } architectureRoot)
            yield return architectureRoot;
        if (variable("DOTNET_ROOT") is { Length: > 0 } root)
            yield return root;
        yield return Join(home, ".dotnet");
        switch (os)
        {
            case HostOS.Windows:
                // The default folder of dotnet-install.ps1.
                if (variable("LOCALAPPDATA") is { Length: > 0 } localAppData)
                    yield return Join(localAppData, "Microsoft", "dotnet");
                // ProgramW6432 is the native Program Files, also in an x86 process.
                if ((variable("ProgramW6432") ?? variable("ProgramFiles")) is { Length: > 0 } programFiles)
                {
                    yield return Join(programFiles, "dotnet");
                    if (architecture == Architecture.X64)
                        yield return Join(programFiles, "dotnet", "x64"); // where Windows on Arm installs the x64 .NET
                }
                break;
            case HostOS.MacOS:
                yield return "/usr/local/share/dotnet";
                yield return "/opt/homebrew/opt/dotnet/libexec";
                yield return "/usr/local/opt/dotnet/libexec";
                break;
            default:
                yield return "/usr/share/dotnet";
                yield return "/usr/lib/dotnet"; // Ubuntu's packages
                yield return "/usr/lib64/dotnet"; // Fedora's packages
                yield return "/snap/dotnet-sdk/current";
                break;
        }
    }

    /// <summary>
    /// The root of the install a muxer runs: its own folder when the shared frameworks are next to it (after following a
    /// link), else what the muxer says, for a version manager's script or a snap wrapper; null when it lists no runtime.
    /// </summary>
    static string? RealRoot(string muxer)
    {
        try
        {
            var target = new FileInfo(muxer).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? muxer;
            var directory = Path.GetDirectoryName(target)!;
            if (Directory.Exists(Path.Combine(directory, "shared")))
                return directory;
        }
        catch (IOException)
        {
            // A dangling link.
            return null;
        }
        return RootFromListRuntimes(RunForOutput(muxer, "--list-runtimes"));
    }

    /// <summary>
    /// The root in the output of <c>dotnet --list-runtimes</c>, whose lines have a fixed format that is not translated:
    /// <c>Microsoft.NETCore.App 10.0.1 [&lt;root&gt;/shared/Microsoft.NETCore.App]</c>. Null when no line has it.
    /// </summary>
    internal static string? RootFromListRuntimes(string? output)
    {
        foreach (var rawLine in (output ?? "").Split('\n'))
        {
            var line = rawLine.Trim();
            var open = line.IndexOf('[');
            if (!line.StartsWith("Microsoft.NETCore.App ", StringComparison.Ordinal) || open < 0 || !line.EndsWith(']'))
                continue;
            if (Parent(Parent(line[(open + 1)..^1])) is { Length: > 0 } root)
                return root;
        }
        return null;

        // Separators of both kinds, whatever the OS that runs this.
        static string? Parent(string? path)
        {
            var trimmed = path?.TrimEnd('/', '\\');
            var index = trimmed?.LastIndexOfAny(['/', '\\']) ?? -1;
            return index > 0 ? trimmed![..index] : null;
        }
    }

    static string? RunForOutput(string program, string argument)
    {
        try
        {
            var startInfo = new ProcessStartInfo(program, argument)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(startInfo);
            if (process == null)
                return null;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The processor of the machine, not of this process: an x64 process emulated on arm64 gets <see cref="Architecture.Arm64"/>.</summary>
    internal static Architecture MachineArchitecture()
    {
        if (OperatingSystem.IsWindows()
            && Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Environment", "PROCESSOR_ARCHITECTURE", null) is string name)
        {
            switch (name.ToUpperInvariant())
            {
                case "AMD64": return Architecture.X64;
                case "ARM64": return Architecture.Arm64;
                case "X86": return Architecture.X86;
            }
        }
        return RuntimeInformation.OSArchitecture;
    }

    /// <summary>The processor an executable is built for, from its PE, ELF or Mach-O header; null when unknown, as for a universal Mach-O.</summary>
    internal static Architecture? ReadArchitecture(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return ReadArchitecture(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static Architecture? ReadArchitecture(Stream stream)
    {
        Span<byte> header = stackalloc byte[64];
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
            return null;
        if (header[0] == 'M' && header[1] == 'Z')
        {
            stream.Position = BinaryPrimitives.ReadInt32LittleEndian(header[0x3C..]);
            Span<byte> pe = stackalloc byte[6];
            if (stream.ReadAtLeast(pe, pe.Length, throwOnEndOfStream: false) < pe.Length || !pe[..4].SequenceEqual("PE\0\0"u8))
                return null;
            return BinaryPrimitives.ReadUInt16LittleEndian(pe[4..]) switch
            {
                0x8664 => Architecture.X64,
                0xAA64 => Architecture.Arm64,
                0x014C => Architecture.X86,
                _ => null,
            };
        }
        if (header[..4].SequenceEqual("\u007FELF"u8))
        {
            return BinaryPrimitives.ReadUInt16LittleEndian(header[0x12..]) switch
            {
                0x3E => Architecture.X64,
                0xB7 => Architecture.Arm64,
                0x03 => Architecture.X86,
                _ => null,
            };
        }
        // 64-bit Mach-O, little-endian; a universal binary (CA FE BA BE) runs on both.
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) == 0xFEEDFACF)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) switch
            {
                0x01000007 => Architecture.X64,
                0x0100000C => Architecture.Arm64,
                _ => null,
            };
        }
        return null;
    }

    public static DotNetInstall FromRoot(string root)
    {
        var runtimes = new Dictionary<string, IReadOnlyList<DotNetVersion>>(StringComparer.OrdinalIgnoreCase);
        var shared = Path.Combine(root, "shared");
        if (Directory.Exists(shared))
        {
            foreach (var frameworkDirectory in Directory.GetDirectories(shared))
                runtimes[Path.GetFileName(frameworkDirectory)] = Versions(frameworkDirectory);
        }
        var sdk = Path.Combine(root, "sdk");
        return new DotNetInstall(root, Path.Combine(root, MuxerName), runtimes, Directory.Exists(sdk) ? Versions(sdk) : []);

        static List<DotNetVersion> Versions(string directory)
            => Directory.GetDirectories(directory)
                .Select(d => DotNetVersion.TryParse(Path.GetFileName(d), out var version) ? version : default)
                .Where(v => v.Major > 0)
                .OrderBy(v => v)
                .ToList();
    }

    /// <summary>Newest installed version of <paramref name="framework"/> within <paramref name="major"/>, or null.</summary>
    public DotNetVersion? Highest(string framework, int major)
    {
        if (!Runtimes.TryGetValue(framework, out var versions))
            return null;
        var matching = versions.Where(v => v.Major == major).ToList();
        return matching.Count > 0 ? matching.Max() : null;
    }

    /// <summary>
    /// Points the apphost of a tool started with <paramref name="startInfo"/> at this install, as an apphost does not look
    /// at the PATH. Only through <c>DOTNET_ROOT_&lt;ARCH&gt;</c>, which apphosts of other architectures ignore: the tool's
    /// children inherit it, and an x64 Game Studio started from an arm64 tool must not load the arm64 .NET.
    /// </summary>
    internal void SetRootVariables(ProcessStartInfo startInfo)
    {
        foreach (var (name, value) in RootVariables())
            startInfo.Environment[name] = value;
    }

    /// <summary>The variables of <see cref="SetRootVariables"/>, for a script that starts the tool.</summary>
    internal IReadOnlyList<KeyValuePair<string, string>> RootVariables()
        => [new("DOTNET_ROOT_" + (ReadArchitecture(MuxerPath) ?? MachineArchitecture()).ToString().ToUpperInvariant(), Root)];

    public bool HasSdk(int major) => Sdks.Any(s => s.Major == major);

    /// <summary>
    /// Whether it runs <c>dotnet tool</c> for a package that needs the SDK <paramref name="major"/>: a release SDK of that
    /// major or later, since the global.json of <c>DotNetTool</c> takes no preview.
    /// </summary>
    public bool HasUsableSdk(int major) => Sdks.Any(x => x.Major >= major && x.Prerelease.Length == 0);

    /// <summary>Whether it runs an app built for .NET <paramref name="major"/> that rolls forward to a newer major, as the launcher does.</summary>
    public bool CanRun(int major) => Majors().Any(x => x >= major);

    /// <summary>Majors with a Microsoft.NETCore.App runtime, ascending.</summary>
    public IEnumerable<int> Majors()
        => Runtimes.TryGetValue("Microsoft.NETCore.App", out var versions) ? versions.Select(v => v.Major).Distinct().OrderBy(m => m) : [];

    /// <summary>The root with its SDKs and .NET runtimes, for logs and error messages.</summary>
    public override string ToString()
    {
        var runtimes = Runtimes.TryGetValue("Microsoft.NETCore.App", out var versions) ? versions : [];
        return $"{Root} (SDKs: {(Sdks.Count > 0 ? string.Join(", ", Sdks) : "none")}; .NET runtimes: {(runtimes.Count > 0 ? string.Join(", ", runtimes) : "none")})";
    }
}

/// <summary>The result of <see cref="DotNetInstall.Find"/>: the install taken, if any, and why each other one was skipped.</summary>
internal sealed record DotNetSearch(DotNetInstall? Install, IReadOnlyList<string> Skipped);
