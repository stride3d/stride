// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Stride.Core.Assets;

/// <summary>
/// Finds the .NET SDK that <c>dotnet build</c> uses in a folder: the one the nearest <c>global.json</c> asks for (with its
/// <c>rollForward</c> and <c>allowPrerelease</c> rules), else the newest installed. It asks hostfxr, as the <c>dotnet</c>
/// muxer does. Framework-only on purpose: it's linked into the launcher, the CLI, the NuGet resolver and the asset tools.
/// </summary>
internal static class DotNetSdkResolver
{
    /// <summary>The SDK folder to use instead of resolving one, set by the asset compiler targets to the SDK of their build.</summary>
    public const string SdkDirectoryEnv = "STRIDE_MSBUILD_SDK";

    /// <summary>The result of a resolution.</summary>
    /// <param name="Directory">The SDK folder (<c>sdk/11.0.100</c>), or null when no installed SDK matches.</param>
    /// <param name="GlobalJsonPath">The global.json that applied, if any.</param>
    /// <param name="RequestedVersion">The version that global.json asks for, if any.</param>
    public sealed record Sdk(string? Directory, string? GlobalJsonPath, string? RequestedVersion)
    {
        /// <summary>The SDK's version, its folder name.</summary>
        public string? Version => Directory != null ? Path.GetFileName(Path.TrimEndingDirectorySeparator(Directory)) : null;

        /// <summary>The SDK's major, which is the .NET major its MSBuild needs.</summary>
        public int? Major => MajorOf(Version);
    }

    /// <summary>
    /// Resolves the SDK of the dotnet root <paramref name="dotnetRoot"/> for <paramref name="workingDirectory"/>; null when
    /// hostfxr can't be loaded from that root.
    /// </summary>
    public static Sdk? Resolve(string dotnetRoot, string workingDirectory)
    {
        var hostfxrPath = FindHostfxr(dotnetRoot);
        if (hostfxrPath == null || !NativeLibrary.TryLoad(hostfxrPath, out var hostfxr))
            return null;
        if (!NativeLibrary.TryGetExport(hostfxr, "hostfxr_resolve_sdk2", out var export))
            return null;

        string? directory = null, globalJson = null, requested = null;
        ResultCallback callback = (key, value) =>
        {
            var text = OperatingSystem.IsWindows() ? Marshal.PtrToStringUni(value) : Marshal.PtrToStringUTF8(value);
            switch (key)
            {
                case ResultKey.ResolvedSdkDirectory: directory = text; break;
                case ResultKey.GlobalJsonPath: globalJson = text; break;
                case ResultKey.RequestedVersion: requested = text; break;
            }
        };
        var resolve = Marshal.GetDelegateForFunctionPointer<ResolveSdk2>(export);
        var exeDir = ToNative(Path.GetFullPath(dotnetRoot));
        var workingDir = ToNative(Path.GetFullPath(workingDirectory));
        try
        {
            // Prereleases allowed, as the muxer does without a global.json that says otherwise
            resolve(exeDir, workingDir, 0, callback);
        }
        finally
        {
            Marshal.FreeCoTaskMem(exeDir);
            Marshal.FreeCoTaskMem(workingDir);
            GC.KeepAlive(callback);
        }
        return new Sdk(directory, globalJson, requested);
    }

    /// <summary>The root of the .NET installation this process runs on, or null.</summary>
    public static string? CurrentDotNetRoot()
    {
        // <root>/shared/Microsoft.NETCore.App/<version>/Microsoft.NETCore.App.deps.json
        return AppContext.GetData("FX_DEPS_FILE") is string depsFile && depsFile.Length > 0
            ? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(depsFile))))
            : null;
    }

    /// <summary>Major of an SDK version (<c>11.0.100-rc.1</c>), or null.</summary>
    public static int? MajorOf(string? version)
    {
        var dot = version?.IndexOf('.') ?? -1;
        return dot > 0 && int.TryParse(version![..dot], out var major) ? major : null;
    }

    // The newest <root>/host/fxr/<version>, which is the one the muxer of that root loads.
    static string? FindHostfxr(string dotnetRoot)
    {
        var fxr = Path.Combine(dotnetRoot, "host", "fxr");
        if (!System.IO.Directory.Exists(fxr))
            return null;
        var name = OperatingSystem.IsWindows() ? "hostfxr.dll" : OperatingSystem.IsMacOS() ? "libhostfxr.dylib" : "libhostfxr.so";
        return System.IO.Directory.GetDirectories(fxr)
            .Select(d => (Path: Path.Combine(d, name), Version: System.Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null))
            .Where(c => c.Version != null && File.Exists(c.Path))
            .OrderByDescending(c => c.Version)
            .Select(c => c.Path)
            .FirstOrDefault();
    }

    // hostfxr takes UTF-16 strings on Windows and UTF-8 elsewhere
    static IntPtr ToNative(string text) => OperatingSystem.IsWindows() ? Marshal.StringToCoTaskMemUni(text) : Marshal.StringToCoTaskMemUTF8(text);

    enum ResultKey
    {
        ResolvedSdkDirectory = 0,
        GlobalJsonPath = 1,
        RequestedVersion = 2,
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int ResolveSdk2(IntPtr exeDir, IntPtr workingDir, int flags, ResultCallback result);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void ResultCallback(ResultKey key, IntPtr value);
}
