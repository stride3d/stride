// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Stride.DotNetEnvironment;

/// <summary>The per-user folders that the launcher, its bootstrapper and its update script share.</summary>
internal static class StrideFolders
{
    /// <summary><c>%LocalAppData%\stride</c>, <c>~/.local/share/stride</c> or <c>~/Library/Application Support/stride</c>.</summary>
    public static string Data { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "stride");

    public static string Logs => Path.Combine(Data, "logs");
}

/// <summary>
/// A log file of one component (<c>bootstrapper</c>, <c>update</c>, <c>launcher</c>) in <see cref="StrideFolders.Logs"/>,
/// that error messages point to. Writing never throws: a log that can't be written must not stop a start.
/// </summary>
internal sealed class StrideLog
{
    const long MaxSize = 1024 * 1024;

    readonly object writeLock = new();

    public string Path { get; }

    /// <summary>Opens <c>&lt;name&gt;.log</c>; a file over 1 MB first moves to <c>&lt;name&gt;.1.log</c>, replacing the one before.</summary>
    public StrideLog(string name, string? directory = null)
    {
        directory ??= StrideFolders.Logs;
        Path = System.IO.Path.Combine(directory, name + ".log");
        try
        {
            Directory.CreateDirectory(directory);
            if (new FileInfo(Path) is { Exists: true, Length: > MaxSize })
                File.Move(Path, System.IO.Path.Combine(directory, name + ".1.log"), overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another process has it open: it grows a bit more until the next start.
        }
    }

    /// <summary>Appends a line with the time and the process id; each line of <paramref name="message"/> is indented under it.</summary>
    public void Write(string message)
    {
        var text = new StringBuilder()
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(" [").Append(Environment.ProcessId).Append("] ")
            .Append(message.TrimEnd().Replace("\n", "\n    "))
            .Append('\n')
            .ToString();
        lock (writeLock)
        {
            try
            {
                // Shared, so that the bootstrapper and the launcher it waits for can both write.
                using var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Can't write to {Path}: {e.Message}");
            }
        }
    }
}
