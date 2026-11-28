// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Stride.DotNetEnvironment;

internal enum StartOutcome { Started, Exited, TimedOut }

/// <summary>How a start ended: <paramref name="ExitCode"/> is set for <see cref="StartOutcome.Exited"/>.</summary>
internal sealed record StartResult(StartOutcome Outcome, int? ExitCode = null);

/// <summary>
/// Tells whoever starts the launcher whether its window came up. The starter creates a token file and passes its path in
/// <see cref="TokenVariable"/>; the launcher deletes it once it shows its main window, or its message that another
/// launcher already runs. A launcher that exits first, or a token still there at the timeout, is a failed start. Failed
/// starts in a row are counted until the next good one, so that a starter can offer a repair.
/// </summary>
internal static class StartHandshake
{
    public const string TokenVariable = "STRIDE_LAUNCHER_START_TOKEN";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    const string TokenExtension = ".token";

    /// <summary>Where the tokens and the count of failed starts are; tests redirect it.</summary>
    internal static string Directory { get; set; } = Path.Combine(StrideFolders.Data, "start");

    static string FailuresFile => Path.Combine(Directory, "failed-starts");

    /// <summary>Starter side: a new token file, whose path goes in <see cref="TokenVariable"/> of the started process.</summary>
    public static string CreateToken()
    {
        System.IO.Directory.CreateDirectory(Directory);
        // Tokens of starters that died before their launcher came up.
        foreach (var old in System.IO.Directory.EnumerateFiles(Directory, "*" + TokenExtension))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1))
                    File.Delete(old);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The next start tries again.
            }
        }
        var token = Path.Combine(Directory, Guid.NewGuid().ToString("N") + TokenExtension);
        File.WriteAllBytes(token, []);
        return token;
    }

    /// <summary>Starter side: waits until the launcher deletes <paramref name="token"/>, exits, or <paramref name="timeout"/> passes.</summary>
    public static Task<StartResult> WaitAsync(Process process, string token, TimeSpan timeout, CancellationToken cancellationToken = default)
        => WaitAsync(token, () => process.HasExited ? process.ExitCode : null, timeout, cancellationToken);

    /// <param name="exitCode">The exit code of the started process, or null while it runs.</param>
    internal static async Task<StartResult> WaitAsync(string token, Func<int?> exitCode, TimeSpan timeout, CancellationToken cancellationToken = default, TimeSpan? pollInterval = null)
    {
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (!File.Exists(token))
                return new StartResult(StartOutcome.Started);
            if (exitCode() is { } code)
            {
                // It may have shown its window and then exited between the two checks.
                return File.Exists(token) ? new StartResult(StartOutcome.Exited, code) : new StartResult(StartOutcome.Started);
            }
            if (stopwatch.Elapsed >= timeout)
                return new StartResult(StartOutcome.TimedOut);
            await Task.Delay(interval, cancellationToken);
        }
    }

    /// <summary>Starter side: counts a failed start; returns how many failed in a row, this one included.</summary>
    public static int RecordFailedStart()
    {
        var count = ReadFailures() + 1;
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(FailuresFile, count.ToString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The count only decides when to offer a repair first.
        }
        return count;
    }

    /// <summary>Failed starts in a row since the last good one.</summary>
    public static int ReadFailures()
    {
        try
        {
            return int.TryParse(File.ReadAllText(FailuresFile), out var count) ? count : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Launcher side, once it shows a window: deletes the token of its starter, if any, and resets the count of
    /// failed starts. The variable is cleared, so that the processes the launcher starts don't see it.
    /// </summary>
    public static void SignalStarted()
    {
        var token = Environment.GetEnvironmentVariable(TokenVariable);
        Environment.SetEnvironmentVariable(TokenVariable, null);
        TryDelete(FailuresFile);
        // Only a token of ours: the variable must not make the launcher delete another file.
        if (token != null && IsToken(token))
            TryDelete(token);

        static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The starter reports a timeout: the launcher can't do more about it.
            }
        }
    }

    internal static bool IsToken(string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        return fullPath.EndsWith(TokenExtension, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetDirectoryName(fullPath), Path.GetFullPath(Directory), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }
}
