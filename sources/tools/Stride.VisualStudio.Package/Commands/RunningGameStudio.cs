// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace Stride.VisualStudio.Commands;

/// <summary>
/// Finds a running Game Studio that has a solution open, or is still opening it, and brings it to the front.
/// </summary>
internal static class RunningGameStudio
{
    // Stride.GameStudio.exe, or dotnet.exe running Stride.GameStudio.dll when Game Studio restarted itself on another .NET.
    private const string Query =
        "SELECT ProcessId, CommandLine FROM Win32_Process " +
        "WHERE Name LIKE 'Stride.GameStudio%' OR (Name = 'dotnet.exe' AND CommandLine LIKE '%Stride.GameStudio%')";

    /// <summary>A Game Studio found with a solution open.</summary>
    /// <param name="Description">For a message: its window title, or its process ID while it has no window (still starting, or still closing).</param>
    /// <param name="Window">Its main window, or 0 while it has none.</param>
    internal readonly record struct Found(string Description, nint Window);

    /// <summary>
    /// Brings to the front the Game Studio that has <paramref name="solutionPath"/> open or is opening it.
    /// </summary>
    /// <returns>That Game Studio, for a message, or <c>null</c> when none runs.</returns>
    public static string? TryActivate(string solutionPath)
    {
        if (Find(solutionPath) is not { } found)
            return null;
        BringToFront(found.Window);
        return found.Description;
    }

    /// <summary>
    /// Finds the Game Studio that has <paramref name="solutionPath"/> open or is opening it, or <c>null</c> when none runs.
    /// </summary>
    public static Found? Find(string solutionPath)
    {
        // The Game Studio that has the solution open can be older than the solution's references (opened before a hand bump,
        // or the one that created it): one that doesn't announce its session is looked for too.
        var matches = FindAnnouncedProcess(solutionPath);
        if (matches.Count == 0)
            matches = FindProcesses(solutionPath);
        try
        {
            if (matches.Count == 0)
                return null;

            // When Game Studio restarted itself, the first process has no window: take the one that has.
            if (matches.FirstOrDefault(process => process.MainWindowHandle != 0) is { } shown)
                return new Found($"{shown.MainWindowTitle} (process {shown.Id})", shown.MainWindowHandle);
            return new Found($"Game Studio (process {matches[0].Id}, no window: still starting, or still closing)", 0);
        }
        finally
        {
            foreach (var process in matches)
                process.Dispose();
        }
    }

    private static List<Process> FindAnnouncedProcess(string solutionPath)
    {
        if (GameStudioSession.FindProcessId(solutionPath) is not { } processId)
            return [];

        try
        {
            return [Process.GetProcessById(processId)];
        }
        catch (ArgumentException)
        {
            // Exited since it was read.
            return [];
        }
    }

    // A Game Studio that doesn't announce its session, before 4.4.4: found by its command line, or by its window title.
    private static List<Process> FindProcesses(string solutionPath)
    {
        var solution = Path.GetFullPath(solutionPath);
        var titlePrefixes = new[] { $"{Path.GetFileName(solution)} - ", $"{Path.GetFileName(solution)}* - " };

        var matches = new List<Process>();
        using var searcher = new ManagementObjectSearcher(Query);
        using var results = searcher.Get();
        foreach (var result in results)
        {
            using (result)
            {
                Process process;
                try
                {
                    process = Process.GetProcessById(Convert.ToInt32(result["ProcessId"]));
                }
                catch (ArgumentException)
                {
                    // Exited since the query.
                    continue;
                }

                // The solution on the command line is the one Game Studio opens, from its first second. Without one, the
                // user picked it in Game Studio, and only the window title names it (its file name only), once it is open.
                var commandLine = (result["CommandLine"] as string)?.Replace('/', '\\') ?? string.Empty;
                var opened = commandLine.Contains(".sln", StringComparison.OrdinalIgnoreCase)
                    ? commandLine.Contains(solution, StringComparison.OrdinalIgnoreCase)
                    : titlePrefixes.Any(prefix => process.MainWindowTitle.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (opened)
                    matches.Add(process);
                else
                    process.Dispose();
            }
        }

        return matches;
    }

    /// <summary>Brings <paramref name="window"/> to the front, restored when minimized; none when it is 0.</summary>
    public static void BringToFront(nint window)
    {
        if (window == 0)
            return;
        if (IsIconic(window))
            ShowWindow(window, SW_RESTORE);

        if (SetForegroundWindow(window))
            return;

        // Windows lets only the process that has the user's input take the foreground, and that is Visual Studio, not
        // the extension host. Sharing the input state of Visual Studio's thread for the call gives the extension that right.
        var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var currentThread = GetCurrentThreadId();
        if (!AttachThreadInput(currentThread, foregroundThread, true))
            return;
        try
        {
            BringWindowToTop(window);
            SetForegroundWindow(window);
        }
        finally
        {
            AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
