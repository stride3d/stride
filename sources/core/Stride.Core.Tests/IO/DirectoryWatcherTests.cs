// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_PLATFORM_DESKTOP

using System.Security.AccessControl;
using System.Security.Principal;
using Stride.Core.IO;
using Xunit;

namespace Stride.Core.Tests.IO;

public class DirectoryWatcherTests : IDisposable
{
    private readonly string testDirectory;
    private readonly DirectoryWatcher watcher;

    public DirectoryWatcherTests()
    {
        testDirectory = Path.Combine(Path.GetTempPath(), $"DirectoryWatcherTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDirectory);
        watcher = new DirectoryWatcher();
    }

    public void Dispose()
    {
        watcher.Dispose();
        if (Directory.Exists(testDirectory))
        {
            try
            {
                Directory.Delete(testDirectory, recursive: true);
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [Fact]
    public void Constructor_DefaultFileFilter_IsSetToAllFiles()
    {
        Assert.Equal("*.*", watcher.FileFilter);
    }

    [Fact]
    public void Constructor_CustomFileFilter_IsSetCorrectly()
    {
        using var customWatcher = new DirectoryWatcher("*.txt");

        Assert.Equal("*.txt", customWatcher.FileFilter);
    }

    [Fact]
    public void Constructor_NullFileFilter_UsesDefaultFilter()
    {
        using var nullFilterWatcher = new DirectoryWatcher(null);

        Assert.Equal("*.*", nullFilterWatcher.FileFilter);
    }

    [Fact]
    public void Track_AddsDirectoryToTrackedList()
    {
        watcher.Track(testDirectory);

        var trackedDirs = watcher.GetTrackedDirectories();
        Assert.Contains(testDirectory, trackedDirs, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnTrack_RemovesDirectoryFromTrackedList()
    {
        watcher.Track(testDirectory);
        Assert.Contains(testDirectory, watcher.GetTrackedDirectories(), StringComparer.OrdinalIgnoreCase);

        watcher.UnTrack(testDirectory);

        var trackedDirs = watcher.GetTrackedDirectories();
        Assert.DoesNotContain(testDirectory, trackedDirs, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetTrackedDirectories_ReturnsEmptyListInitially()
    {
        using var newWatcher = new DirectoryWatcher();

        var trackedDirs = newWatcher.GetTrackedDirectories();

        Assert.NotNull(trackedDirs);
        Assert.Empty(trackedDirs);
    }

    [Fact]
    public void Track_WithFilePath_TracksParentDirectory()
    {
        var testFile = Path.Combine(testDirectory, "test.txt");
        File.WriteAllText(testFile, "test");

        watcher.Track(testFile);

        var trackedDirs = watcher.GetTrackedDirectories();
        Assert.Contains(testDirectory, trackedDirs, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Modified_EventIsRaised_OnFileCreation()
    {
        using var eventRaised = new ManualResetEventSlim();
        watcher.Modified += (sender, e) => eventRaised.Set();
        watcher.Track(testDirectory);

        // Give watcher time to initialize
        Thread.Sleep(500);

        var testFile = Path.Combine(testDirectory, "newfile.txt");
        File.WriteAllText(testFile, "content");

        Assert.True(eventRaised.Wait(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void AWatchThatFailedStartsAgainAndReportsThatChangesMayHaveBeenMissed()
    {
        using var missed = new ManualResetEventSlim();
        string? missedDirectory = null;
        watcher.ChangesMissed += (sender, e) =>
        {
            missedDirectory = e.Directory;
            missed.Set();
        };
        using var created = new ManualResetEventSlim();
        watcher.Modified += (sender, e) =>
        {
            if (e.Name == "after.txt")
                created.Set();
        };
        watcher.Track(testDirectory);

        // As when the buffer of the events overflows, or the system stops the watch
        watcher.RaiseWatchError(testDirectory, new InternalBufferOverflowException());

        Assert.True(missed.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(testDirectory, missedDirectory, ignoreCase: true);
        Assert.Contains(testDirectory, watcher.GetTrackedDirectories(), StringComparer.OrdinalIgnoreCase);

        // The new watch reports the changes
        File.WriteAllText(Path.Combine(testDirectory, "after.txt"), "content");
        Assert.True(created.Wait(TimeSpan.FromSeconds(10)));
    }

    [SkippableFact]
    public void AWatchThatCannotStartStartsOnceTheSystemAllowsIt()
    {
        Skip.IfNot(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "The test denies the listing of a folder on Windows or Linux");
        Skip.If(OperatingSystem.IsLinux() && Environment.UserName == "root", "root can list every folder");

        using var missed = new ManualResetEventSlim();
        watcher.ChangesMissed += (sender, e) => missed.Set();
        using var created = new ManualResetEventSlim();
        watcher.Modified += (sender, e) =>
        {
            if (e.Name == "after.txt")
                created.Set();
        };

        // The folder can't be listed, so its watch fails, as past the inotify limits on Linux: Windows throws, .NET on Linux raises an
        // error while the watch starts
        SetListable(testDirectory, false);
        try
        {
            watcher.Track(testDirectory);
            Assert.Contains(testDirectory, watcher.GetTrackedDirectories(), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            SetListable(testDirectory, true);
        }

        // The check thread starts the watch, which then reports the changes
        Assert.True(missed.Wait(TimeSpan.FromSeconds(10)));
        File.WriteAllText(Path.Combine(testDirectory, "after.txt"), "content");
        Assert.True(created.Wait(TimeSpan.FromSeconds(10)));
    }

    private static void SetListable(string directory, bool listable)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(directory);
            var denyList = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
            var security = info.GetAccessControl();
            if (listable)
                security.RemoveAccessRule(denyList);
            else
                security.AddAccessRule(denyList);
            info.SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(directory, listable ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.None);
        }
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        using var disposableWatcher = new DirectoryWatcher();

        disposableWatcher.Dispose();
        disposableWatcher.Dispose(); // Should not throw
    }

    [Fact]
    public void Track_InvalidPath_DoesNotThrow()
    {
        // Should not throw according to documentation
        watcher.Track("C:\\NonExistentDirectory\\InvalidPath");
    }

    [Fact]
    public void UnTrack_InvalidPath_DoesNotThrow()
    {
        // Should not throw according to documentation
        watcher.UnTrack("C:\\NonExistentDirectory\\InvalidPath");
    }
}

#endif
