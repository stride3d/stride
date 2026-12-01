// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Stride.DotNetEnvironment;

/// <summary>
/// The update of the tool that a script runs once the launcher has exited. The script writes <see cref="StartedPath"/>
/// first and deletes it once the update is done, before it starts the launcher again. A start meanwhile would run the old
/// version while <c>dotnet tool update</c> replaces it, or install the tool at the same time: it waits for the script instead.
/// </summary>
internal static class ToolUpdateState
{
    /// <summary>Longer than the script waits for the launcher to exit, with the update: an older file is one that a killed script left.</summary>
    static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(30);

    public const string RunningMessage = "Stride Launcher is updating. It starts again when the update is done.";

    public static string Folder => Path.Combine(StrideFolders.Data, "update");

    /// <summary>Holds the process ID of the script. The Windows script can't tell its own: the launcher that started it writes it.</summary>
    public static string StartedPath => Path.Combine(Folder, "started");

    public static bool IsRunning() => IsRunning(StartedPath, DateTime.UtcNow, ProcessExists);

    internal static bool IsRunning(string startedPath, DateTime utcNow, Func<int, bool> processExists)
    {
        try
        {
            var file = new FileInfo(startedPath);
            if (!file.Exists || utcNow - file.LastWriteTimeUtc > MaxDuration)
                return false;
            // Without an ID yet, the launcher that started the script is still there.
            return !int.TryParse(File.ReadAllText(startedPath).Trim(), out var processId) || processId <= 0 || processExists(processId);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The script deletes it right now.
            return false;
        }
    }

    static bool ProcessExists(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            // It exists, but can't be opened.
            return true;
        }
    }
}
