// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_PLATFORM_DESKTOP
using System.Diagnostics;
using Stride.Core.Diagnostics;

namespace Stride.Core.IO;

public partial class DirectoryWatcher
{
    // How long a watch that failed again right after it started again waits before the next start: doubled at each failure
    private static readonly TimeSpan MinRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, DirectoryWatcherItem> watchers = new(StringComparer.CurrentCultureIgnoreCase);

    private void InitializeInternal()
    {
        watcherCheckThread = new Thread(SafeAction.Wrap(RunCheckWatcher)) { IsBackground = true, Name = "RunCheckWatcher thread" };
        watcherCheckThread.Start();
    }

    private void DisposeInternal()
    {
        foreach (var watcher in watchers.Values)
        {
            if (watcher.Watcher != null)
            {
                DisposeNativeWatcher(watcher.Watcher);
            }
            watcher.Watcher = null;
        }
        watchers.Clear();
    }

    private List<string> GetTrackedDirectoriesInternal()
    {
        List<string> directories;
        lock (watchers)
        {
            directories = ListTrackedDirectories().Select(pair => pair.Key).ToList();
        }
        directories.Sort();
        return directories;
    }

    private void TrackInternal(string path)
    {
        var info = GetDirectoryInfoFromPath(path);
        if (info == null)
        {
            return;
        }

        lock (watchers)
        {
            Track(info, true);
        }
    }

    private void UnTrackInternal(string path)
    {
        var info = GetDirectoryInfoFromPath(path);
        if (info == null)
        {
            return;
        }

        lock (watchers)
        {
            if (!watchers.TryGetValue(info.FullName, out var watcher))
            {
                return;
            }

            UnTrack(watcher, true);
        }
    }

    private void RunCheckWatcher()
    {
        try
        {
            while (!exitThread.Wait(SleepBetweenWatcherCheck))
            {
                List<string>? restarted = null;
                lock (watchers)
                {
                    var list = ListTrackedDirectories().ToList();
                    foreach (var watcherKeyPath in list)
                    {
                        if (!watcherKeyPath.Value.IsPathExist())
                        {
                            UnTrack(watcherKeyPath.Value, true);
                            OnModified(this, new FileEvent(FileEventChangeType.Deleted, Path.GetFileName(watcherKeyPath.Value.Path), watcherKeyPath.Value.Path));
                        }
                    }

                    // A watch started again at an earlier check, with no error since, runs: its listeners can look for what it missed
                    foreach (var (path, watcher) in ListTrackedDirectories().Where(pair => pair.Value.Restarted && !pair.Value.Failed).ToList())
                    {
                        watcher.Restarted = false;
                        watcher.RetryDelay = TimeSpan.Zero;
                        (restarted ??= []).Add(path);
                    }

                    var due = ListTrackedDirectories()
                        .Select(pair => pair.Value)
                        .Where(watcher => watcher.Failed && Stopwatch.GetElapsedTime(watcher.FailedAt) >= watcher.RetryDelay)
                        .ToList();
                    foreach (var watcher in due)
                    {
                        Restart(watcher);
                    }

                    // If no more directories are tracked, clear completely the watchers tree
                    if (!ListTrackedDirectories().Any())
                    {
                        watchers.Clear();
                    }
                }

                // Outside of the lock: a listener can track other files
                foreach (var path in restarted ?? [])
                {
                    try
                    {
                        OnChangesMissed(this, new ChangesMissedEventArgs(path));
                    }
                    catch (Exception ex)
                    {
                        // A listener must not end the checks
                        Trace.WriteLine($"Unexpected exception in a listener of ChangesMissed: {ex}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Unexpected end of thread {ex}");
            //Console.WriteLine("Unexpected exception {0}", ex);
        }
    }

    private IEnumerable<KeyValuePair<string, DirectoryWatcherItem>> ListTrackedDirectories()
    {
        return watchers.Where(pair => pair.Value.IsWatched);
    }

    private DirectoryInfo? GetDirectoryInfoFromPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        path = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), path));

        // 1) Extract directory information from path
        DirectoryInfo info;
        if (File.Exists(path))
        {
            path = Path.GetDirectoryName(path);
        }

        if (path != null && Directory.Exists(path))
        {
            // TODO : Need to investigate later whether ToLower method is safe to remove for Windows OS
            info = new DirectoryInfo(OperatingSystem.IsLinux() ? path :  path.ToLowerInvariant());
        }
        else
        {
            return null;
        }

        return info;
    }

    private IEnumerable<DirectoryWatcherItem> ListTracked(IEnumerable<DirectoryInfo> directories)
    {
        foreach (var directoryInfo in directories)
        {
            if (watchers.TryGetValue(directoryInfo.FullName, out var watcher))
            {
                yield return watcher;
            }
        }
    }

    private IEnumerable<DirectoryWatcherItem> ListTrackedChildren(DirectoryWatcherItem watcher)
    {
        return ListTracked(watcher.ListChildrenDirectories());
    }

    private int CountTracked(IEnumerable<DirectoryInfo> directories)
    {
        return ListTracked(directories).Count(watcher => watcher.IsWatched);
    }

    private DirectoryWatcherItem Track(DirectoryInfo info, bool watcherNode)
    {
        if (watchers.TryGetValue(info.FullName, out var watcher))
        {
            if (!watcher.IsWatched && watcherNode)
            {
                StartWatch(watcher);
            }
            watcher.TrackCount++;
            return watcher;
        }

        var parent = info.Parent != null ? Track(info.Parent, false) : null;

        if (parent != null && watcherNode)
        {
            if (parent.IsWatched)
            {
                return parent;
            }

            var childrenDirectoryList = parent.ListChildrenDirectories().ToList();
            var countTracked = CountTracked(childrenDirectoryList);

            var newCount = countTracked + 1;
            if (newCount == childrenDirectoryList.Count && newCount > 1)
            {
                UnTrack(parent, false);
                StartWatch(parent);
                return parent;
            }
        }

        watcher = new DirectoryWatcherItem(info) { Parent = parent };
        if (watcherNode)
        {
            StartWatch(watcher);
        }
        watchers.Add(watcher.Path, watcher);

        watcher.TrackCount++;
        return watcher;
    }

    private void UnTrack(DirectoryWatcherItem watcher, bool removeWatcherFromGlobals)
    {
        foreach (var child in ListTrackedChildren(watcher))
        {
            UnTrack(child, true);
        }

        watcher.TrackCount--;

        if (watcher.TrackCount == 0)
        {
            if (watcher.Watcher != null)
            {
                DisposeNativeWatcher(watcher.Watcher);
                watcher.Watcher = null;
            }
            watcher.Failed = false;
            watcher.Restarted = false;
            watcher.RetryDelay = TimeSpan.Zero;

            watcher.Parent = null;

            if (removeWatcherFromGlobals)
            {
                watchers.Remove(watcher.Path);
            }
        }
    }

    private void StartWatch(DirectoryWatcherItem watcher)
    {
        watcher.Failed = false;
        try
        {
            // A watch that started with an error runs without the changes it could not watch until it starts again
            watcher.Watcher = CreateFileSystemWatcher(watcher.Path, out var startError);
            if (startError != null)
                Fail(watcher, startError);
        }
        catch (Exception ex)
        {
            watcher.Watcher = null;
            Fail(watcher, ex);
        }
    }

    /// <summary>
    /// Starts again a watch that failed or could not start. The caller holds the lock of <see cref="watchers"/>.
    /// </summary>
    private void Restart(DirectoryWatcherItem watcher)
    {
        // The old watch stops first: past a limit of the system, such as the inotify watches on Linux, both may not fit. The
        // listeners find the changes made in between from ChangesMissed.
        if (watcher.Watcher != null)
        {
            DisposeNativeWatcher(watcher.Watcher);
            watcher.Watcher = null;
        }
        watcher.Restarted = true;
        StartWatch(watcher);
    }

    /// <summary>
    /// Marks a watch as failed, for the check thread to start it again. The caller holds the lock of <see cref="watchers"/>.
    /// </summary>
    private static void Fail(DirectoryWatcherItem watcher, Exception? exception)
    {
        // The first error schedules the restart
        if (watcher.Failed)
            return;

        watcher.Failed = true;
        watcher.FailedAt = Stopwatch.GetTimestamp();
        // A watch that fails again before it ran a whole check, as past the Linux inotify limits, waits longer each time
        watcher.RetryDelay = watcher.Restarted
            ? TimeSpan.FromTicks(Math.Clamp(watcher.RetryDelay.Ticks * 2, MinRetryDelay.Ticks, MaxRetryDelay.Ticks))
            : TimeSpan.Zero;
        Trace.WriteLine($"The watch of '{watcher.Path}' failed and starts again in {watcher.RetryDelay.TotalSeconds} s: {exception?.Message}");
    }

    private void DisposeNativeWatcher(FileSystemWatcher watcher)
    {
        //Console.WriteLine("Watcher disposing {0}", watcher.Path);
        watcher.EnableRaisingEvents = false;
        watcher.Changed -= OnModified;
        watcher.Created -= OnModified;
        watcher.Deleted -= OnModified;
        watcher.Renamed -= OnModified;
        watcher.Error -= WatcherOnError;
        watcher.Dispose();
        //Console.WriteLine("Watcher disposed {0}", watcher.Path);
    }

    /// <summary>
    /// Creates the native watcher of a directory and starts it.
    /// </summary>
    /// <param name="directory">The directory, watched with its subdirectories.</param>
    /// <param name="startError">The first error the watcher raised while it started, such as a subdirectory it could not watch past the
    /// Linux inotify limits; the watcher runs without the changes there.</param>
    private FileSystemWatcher CreateFileSystemWatcher(string directory, out Exception? startError)
    {
        //Console.WriteLine("Watcher creating {0}", directory);
        var watcher = new FileSystemWatcher()
            {
                Path = directory,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                Filter = FileFilter,
                IncludeSubdirectories = true,
                // The default 8 KB overflows when a build writes to bin and obj; 64 KB is the most a network share allows
                InternalBufferSize = 64 * 1024,
            };

        watcher.Changed += OnModified;
        watcher.Created += OnModified;
        watcher.Deleted += OnModified;
        watcher.Renamed += OnModified;
        watcher.Error += WatcherOnError;

        // On Linux, .NET 10 raises the errors of the start before EnableRaisingEvents returns, so before the watcher is in watchers
        Exception? error = null;
        ErrorEventHandler onStartError = (_, e) => error ??= e.GetException();
        watcher.Error += onStartError;
        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            // On Linux, past the inotify limits
            DisposeNativeWatcher(watcher);
            throw;
        }
        finally
        {
            watcher.Error -= onStartError;
        }

        startError = error;
        return watcher;
    }

    private void WatcherOnError(object sender, ErrorEventArgs errorEventArgs)
    {
        try
        {
            lock (watchers)
            {
                // The buffer of the events overflowed, or the watch stopped: the check thread starts it again, then tells the
                // listeners that they may have missed changes
                var watcher = watchers.Values.FirstOrDefault(item => item.Watcher == sender);
                if (watcher != null)
                    Fail(watcher, errorEventArgs.GetException());
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Unexpected exception in WatcherOnError: {ex}");
        }
    }

    /// <summary>
    /// Stops the watch of a tracked directory and raises its error, as the file system does when a watch fails.
    /// </summary>
    internal void RaiseWatchError(string path, Exception exception)
    {
        FileSystemWatcher? watcher = null;
        lock (watchers)
        {
            if (GetDirectoryInfoFromPath(path) is { } info && watchers.TryGetValue(info.FullName, out var item))
                watcher = item.Watcher;
        }
        if (watcher == null)
            throw new InvalidOperationException($"The directory '{path}' is not watched.");

        watcher.EnableRaisingEvents = false;
        WatcherOnError(watcher, new ErrorEventArgs(exception));
    }

    private void OnModified(object sender, FileSystemEventArgs e)
    {
        lock (watchers)
        {
            if (e.ChangeType == WatcherChangeTypes.Deleted && watchers.TryGetValue(e.FullPath, out var watcher))
            {
                UnTrack(watcher, true);
            }
        }

        var handler = Modified;
        if (handler != null)
        {
            if (e.ChangeType == WatcherChangeTypes.Renamed)
            {
                var renamedEventArgs = e as RenamedEventArgs;
                OnModified(this, new FileRenameEvent(e.Name, e.FullPath, renamedEventArgs.OldFullPath));
            }
            else
            {
                OnModified(this, new FileEvent((FileEventChangeType)e.ChangeType, e.Name, e.FullPath));
            }
        }
    }

    [DebuggerDisplay("Watched: {IsWatched}, Failed: {Failed}, Path: {Path}")]
    private sealed class DirectoryWatcherItem
    {
        public DirectoryWatcherItem(DirectoryInfo path)
        {
            // TODO : Need to investigate later whether ToLower method is safe to remove for Windows OS
            Path = OperatingSystem.IsLinux() ? path.FullName : path.FullName.ToLowerInvariant();
        }

        public DirectoryWatcherItem? Parent;

        public string Path { get; }

        public bool IsPathExist()
        {
            return Directory.Exists(Path);
        }

        public int TrackCount { get; set; }

        public FileSystemWatcher? Watcher { get; set; }

        /// <summary>
        /// Whether the watch could not start or <see cref="Watcher"/> raised an error: the check thread starts it again once
        /// <see cref="RetryDelay"/> passed since <see cref="FailedAt"/>, and changes may have been missed.
        /// </summary>
        public bool Failed { get; set; }

        /// <summary>
        /// When the watch failed, as a <see cref="Stopwatch"/> timestamp.
        /// </summary>
        public long FailedAt { get; set; }

        /// <summary>
        /// How long the check thread waits after a failure before it starts the watch again.
        /// </summary>
        public TimeSpan RetryDelay { get; set; }

        /// <summary>
        /// Whether the check thread started the watch again and no check ran since: the next check raises ChangesMissed if the
        /// watch did not fail meanwhile.
        /// </summary>
        public bool Restarted { get; set; }

        /// <summary>
        /// Whether the directory is watched, or waits for the check thread to start its watch again.
        /// </summary>
        public bool IsWatched => Watcher != null || Failed;

        public IEnumerable<DirectoryInfo> ListChildrenDirectories()
        {
            var info = new DirectoryInfo(Path);
            try
            {
                if (info.Exists)
                {
                    return info.EnumerateDirectories();
                }
            }
            catch (Exception)
            {
                // An exception can occur if the file is being removed
            }
            return [];
        }
    }
}
#endif
