// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Xunit;

namespace Stride.Cli.Tests;

// Starts an app while the standard output of this process is a pipe that a caller reads, as `stride studio | ...`. In the
// collection that runs one test at a time: no other test may start a process while the pipe is the standard output.
[Collection(CommandRunCollection.Name)]
public sealed class DetachedProcessTests
{
    private const int StandardOutputHandle = -11;

    [Fact]
    public void TheCallerReadsTheEndOfTheOutputWhileTheAppRuns()
    {
        // Elsewhere, the app's standard streams are other pipes in place of these.
        if (!OperatingSystem.IsWindows())
            return;

        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var previous = GetStdHandle(StandardOutputHandle);
        Process? app;
        SetStdHandle(StandardOutputHandle, output.ClientSafePipeHandle.DangerousGetHandle());
        try
        {
            // Runs for a minute, as Game Studio until the user closes it.
            app = DetachedProcess.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul"));
        }
        finally
        {
            SetStdHandle(StandardOutputHandle, previous);
        }
        Assert.NotNull(app);
        using (app)
        {
            try
            {
                // The command exits.
                output.DisposeLocalCopyOfClientHandle();
                var read = output.ReadAsync(new byte[1]).AsTask();
                Assert.True(read.Wait(TimeSpan.FromSeconds(20)), "The app holds the output of the command.");
                Assert.Equal(0, read.Result);
                Assert.False(app.HasExited);
            }
            finally
            {
                app.Kill(entireProcessTree: true);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int id);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int id, nint handle);
}
