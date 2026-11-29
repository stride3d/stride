// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Stride.Tests;

/// <summary>Runs a program with its output redirected, and reads that output without waiting on the processes the program leaves running.</summary>
internal sealed partial class RedirectedProcess : IDisposable
{
    // Once the program has exited, only a process it left running can still write to its output
    private static readonly TimeSpan OutputEndTimeout = TimeSpan.FromSeconds(10);

    private readonly TaskCompletionSource outputEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource errorEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object linesLock = new();
    private bool stopped;

    /// <summary>The running program.</summary>
    public Process Process { get; }

    private RedirectedProcess(Process process) => Process = process;

    /// <summary>Starts <paramref name="startInfo"/>, and gives each line the program writes to <paramref name="onOutput"/> or <paramref name="onError"/>.</summary>
    /// <remarks>The callbacks run on other threads, and never after <see cref="WaitForExit"/> stopped reading or <see cref="Dispose"/> ran.</remarks>
    public static RedirectedProcess Start(ProcessStartInfo startInfo, Action<string> onOutput, Action<string> onError)
    {
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        // dotnet test sets this for its VSTest task when the terminal logger is off, and the programs a test starts inherit it.
        // MSBuild then gives its nodes the output of the process that builds, and a node kept for reuse holds it open while it idles.
        startInfo.Environment.Remove("MSBUILDENSURESTDOUTFORTASKPROCESSES");

        var result = new RedirectedProcess(new Process { StartInfo = startInfo });
        result.Process.OutputDataReceived += (_, e) => result.Receive(e.Data, onOutput, result.outputEnd);
        result.Process.ErrorDataReceived += (_, e) => result.Receive(e.Data, onError, result.errorEnd);
        result.Process.Start();
        result.Process.BeginOutputReadLine();
        result.Process.BeginErrorReadLine();
        return result;
    }

    /// <summary>Waits for the program to exit, then for the end of its output.</summary>
    /// <param name="timeout">How long the program may run.</param>
    /// <param name="onWarning">Called when a process the program left running keeps the output open: the rest of the output is not read.</param>
    /// <returns><see langword="false"/> when the program still runs after <paramref name="timeout"/>.</returns>
    public bool WaitForExit(TimeSpan timeout, Action<string> onWarning)
    {
        // Always a finite wait: the infinite one of Process also waits for the end of the output
        var milliseconds = timeout == System.Threading.Timeout.InfiniteTimeSpan ? int.MaxValue : (int)timeout.TotalMilliseconds;
        if (!Process.WaitForExit(milliseconds))
            return false;

        if (!Task.WaitAll([outputEnd.Task, errorEnd.Task], OutputEndTimeout))
        {
            var holders = OperatingSystem.IsWindows() ? DescribeDescendants() : null;
            StopReading();
            onWarning($"The output of {Path.GetFileName(Process.StartInfo.FileName)} stayed open {OutputEndTimeout.TotalSeconds:0} s after it exited, "
                + $"held by a process it left running{(string.IsNullOrEmpty(holders) ? "" : $" ({holders})")}. The rest of that output is not read.");
        }
        return true;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        StopReading();
        Process.Dispose();
    }

    private void Receive(string? line, Action<string> onLine, TaskCompletionSource end)
    {
        if (line is null)
        {
            end.TrySetResult();
            return;
        }
        lock (linesLock)
        {
            if (!stopped)
                onLine(line);
        }
    }

    private void StopReading()
    {
        lock (linesLock)
            stopped = true;
    }

    // The processes that the program started, and that they started, which still run. Windows only: there a process keeps
    // the id of its parent after that parent exits.
    private string DescribeDescendants()
    {
        var parents = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == -1)
            return "";
        try
        {
            var entry = new ProcessEntry { Size = (uint)Unsafe.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
        }
        finally
        {
            CloseHandle(snapshot);
        }

        DateTime start;
        try { start = Process.StartTime; }
        catch (InvalidOperationException) { return ""; }

        var ancestors = new HashSet<int> { Process.Id };
        var descendants = new List<string>();
        // A parent id can belong to a process that exited, its id since given to another one: the start time tells them apart
        for (var found = true; found;)
        {
            found = false;
            foreach (var (id, parent) in parents)
            {
                if (ancestors.Contains(id) || !ancestors.Contains(parent))
                    continue;
                try
                {
                    using var process = Process.GetProcessById(id);
                    if (process.StartTime < start)
                        continue;
                    descendants.Add($"{process.ProcessName} {id}");
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    continue;
                }
                ancestors.Add(id);
                found = true;
            }
        }
        return string.Join(", ", descendants);
    }

    private const uint SnapProcess = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        public ExeFileName ExeFile;
    }

    // MAX_PATH UTF-16 characters. Not read: Process.ProcessName gives the name.
    [InlineArray(260)]
    private struct ExeFileName
    {
        private ushort first;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(nint snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
