// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;

namespace Stride.Core.Extensions;

/// <summary>
/// Extension methods for <see cref="FileSystemWatcher"/>.
/// </summary>
public static class FileSystemWatcherExtensions
{
    /// <summary>
    /// Starts raising the events of a watcher, or logs a warning and disposes the watcher when the system cannot watch its folder.
    /// </summary>
    /// <param name="watcher">The watcher to start.</param>
    /// <param name="logger">The logger of the warning.</param>
    /// <param name="message">The warning: what is not watched, and what the user misses without it.</param>
    /// <returns><c>true</c> if the watcher raises events; <c>false</c> if it was disposed.</returns>
    public static bool TryEnableRaisingEvents(this FileSystemWatcher watcher, ILogger logger, string message)
    {
        try
        {
            watcher.EnableRaisingEvents = true;
            return true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // Linux throws only when it cannot open an inotify instance (max_user_instances or the system limit). A full watch limit
            // (max_user_watches) or a missing folder raises the Error event instead, and the watcher stays enabled. .NET 11 opens one
            // instance for the process, so it throws only when other processes already use every instance.
            watcher.Dispose();
            logger.Warning(message, e);
            return false;
        }
    }
}
