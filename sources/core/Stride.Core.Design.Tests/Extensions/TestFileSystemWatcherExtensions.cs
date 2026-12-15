// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Xunit;

namespace Stride.Core.Design.Tests.Extensions;

/// <summary>
/// Tests for the <see cref="FileSystemWatcherExtensions"/> class.
/// </summary>
public class TestFileSystemWatcherExtensions
{
    [Fact]
    public void TryEnableRaisingEvents_StartsTheWatcher()
    {
        var directory = Directory.CreateTempSubdirectory("stride-watcher-").FullName;
        try
        {
            using var watcher = new FileSystemWatcher(directory);
            var logger = new LoggerResult();

            Assert.True(watcher.TryEnableRaisingEvents(logger, "Not watched"));
            Assert.True(watcher.EnableRaisingEvents);
            Assert.Empty(logger.Messages);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [SkippableFact]
    public void TryEnableRaisingEvents_WhenTheWatchFails_LogsAWarning()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Linux raises the Error event for a missing folder; it throws only at the inotify instance limits");

        // The folder exists when the watcher is created, not when it starts
        var directory = Directory.CreateTempSubdirectory("stride-watcher-").FullName;
        using var watcher = new FileSystemWatcher(directory);
        Directory.Delete(directory);
        var logger = new LoggerResult();

        Assert.False(watcher.TryEnableRaisingEvents(logger, "Not watched"));

        var message = Assert.Single(logger.Messages);
        Assert.Equal(LogMessageType.Warning, message.Type);
        Assert.Equal("Not watched", message.Text);
        Assert.IsAssignableFrom<IOException>(Assert.IsType<LogMessage>(message).Exception);
    }
}
