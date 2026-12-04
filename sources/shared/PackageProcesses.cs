// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Stride.Core.Assets;

namespace Stride;

/// <summary>
/// Finds what runs from installed Stride packages, which uninstalling them would delete: the launcher asks the user to
/// close it, the CLI refuses.
/// </summary>
internal static partial class PackageProcesses
{
    /// <summary>The processes, other than this one, whose executable is in one of <paramref name="installPaths"/>.</summary>
    public static List<Process> Find(IReadOnlyCollection<string> installPaths)
    {
        var result = new List<Process>();
        var buffer = new char[32767];
        foreach (var process in Process.GetProcesses())
        {
            // Discard ourselves, and processes whose file can't be read (protected, exited...)
            if (process.Id != Environment.ProcessId && GetProcessPath(process, buffer) is { } filename && installPaths.Any(path => IsPathInside(path, filename)))
                result.Add(process);
            else
                process.Dispose();
        }

        return result;
    }

    /// <summary>
    /// Whether a Game Studio runs from one of <paramref name="installPaths"/>: one run by the dotnet muxer is a dotnet process
    /// that <see cref="Find"/> misses, so it holds a marker instead (<see cref="HostInstanceMutex"/>).
    /// </summary>
    public static bool IsEditorRunning(IEnumerable<string> installPaths)
        => installPaths.SelectMany(FrameworkDirectories).Any(HostInstanceMutex.IsHeld);

    /// <summary>The tools/&lt;tfm&gt; and lib/&lt;tfm&gt; folders of <paramref name="installPath"/>, where its executables live.</summary>
    public static IEnumerable<string> FrameworkDirectories(string installPath)
    {
        foreach (var topLevel in new[] { "tools", "lib" })
        {
            var directory = Path.Combine(installPath, topLevel);
            if (!Directory.Exists(directory))
                continue;
            foreach (var frameworkDirectory in Directory.EnumerateDirectories(directory))
                yield return frameworkDirectory;
        }
    }

    private static bool IsPathInside(string folder, string path)
    {
        // Can probably be improved (not sure how stable and unique path could be?)
        return (path.IndexOf(folder, StringComparison.OrdinalIgnoreCase) != -1);
    }

    // Runs for every process: on Windows, a query that doesn't throw, rather than Process.MainModule, which lists the
    // process modules and throws for many processes. The buffer is as long as a Windows path can be (long paths enabled).
    private static string? GetProcessPath(Process process, char[] buffer)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
            if (handle == IntPtr.Zero)
                return null;
            try
            {
                var size = buffer.Length;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            // Many errors can happen when accessing process main module (permission, process killed, etc...)
            return null;
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryFullProcessImageNameW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageName(IntPtr process, uint flags, [Out] char[] exeName, ref int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
