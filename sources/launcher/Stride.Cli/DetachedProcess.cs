// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

/// <summary>Starts an app that outlives this command, such as Game Studio, with none of the command's standard handles.</summary>
/// <remarks>
/// A caller that reads the output of this command through a pipe waits until every process that holds the pipe has exited:
/// an app that got this command's handles would keep it waiting until the user closes the app.
/// </remarks>
internal static partial class DetachedProcess
{
    private const int StandardInputHandle = -10;
    private const int StandardOutputHandle = -11;
    private const int StandardErrorHandle = -12;
    private const uint HandleFlagInherit = 0x1;

    /// <summary>Starts <paramref name="startInfo"/> without a console, its standard streams on pipes that are closed at once; null when it didn't start.</summary>
    public static Process? Start(ProcessStartInfo startInfo)
    {
        startInfo.UseShellExecute = false;
        // A console program, as dotnet, would otherwise share this console and be tied to it.
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        var process = OperatingSystem.IsWindows() ? StartWithoutStandardHandles(startInfo) : Process.Start(startInfo);
        if (process is null)
            return null;
        process.StandardInput.Close();
        process.StandardOutput.Close();
        process.StandardError.Close();
        return process;
    }

    // Windows passes every inheritable handle to a new process, not only its standard ones: the standard handles this command
    // got from its caller are not inheritable while the app starts.
    [SupportedOSPlatform("windows")]
    private static Process? StartWithoutStandardHandles(ProcessStartInfo startInfo)
    {
        var inheritable = new List<nint>();
        foreach (var id in new[] { StandardInputHandle, StandardOutputHandle, StandardErrorHandle })
        {
            // Output and error are often the same handle: it is changed, and restored, once.
            var handle = GetStdHandle(id);
            if (GetHandleInformation(handle, out var flags) && (flags & HandleFlagInherit) != 0 && SetHandleInformation(handle, HandleFlagInherit, 0))
                inheritable.Add(handle);
        }
        try
        {
            return Process.Start(startInfo);
        }
        finally
        {
            foreach (var handle in inheritable)
                SetHandleInformation(handle, HandleFlagInherit, HandleFlagInherit);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int id);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetHandleInformation(nint handle, out uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);
}
