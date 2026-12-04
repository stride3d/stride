// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Stride.Cli.Core;
using Stride.Core;
using Stride.Core.Assets;
using Xunit;

namespace Stride.Cli.Tests;

// What 'stride sdk uninstall' finds running from the packages of a version, in a fake package folder.
public sealed class UninstallTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Stride.Cli.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void FindRunning_ListsTheProcessesOfThePackage()
    {
        // A copy of a system program that waits, as a program of the package: short name, as Linux cuts process names at 15 characters
        var framework = Directory.CreateDirectory(Path.Combine(root, "tools", "net10.0")).FullName;
        var (source, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 60 127.0.0.1")
            : ("/bin/sleep", "60");
        var program = Path.Combine(framework, OperatingSystem.IsWindows() ? "sleeper.exe" : "sleeper");
        File.Copy(source, program);

        using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            Assert.Equal(["sleeper (1)"], StrideVersionManager.FindRunning([root]));
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }

        Assert.Empty(StrideVersionManager.FindRunning([root]));
    }

    [Fact]
    public void FindRunning_ListsAGameStudioRunByDotnetByItsMarker()
    {
        var framework = Directory.CreateDirectory(Path.Combine(root, "lib", "net10.0")).FullName;

        Assert.Empty(StrideVersionManager.FindRunning([root]));
        using (HostInstanceMutex.Hold(framework))
            Assert.Equal(["Game Studio"], StrideVersionManager.FindRunning([root]));
    }

    [Fact]
    public void VersionInUseException_ListsThePrograms()
    {
        var exception = new VersionInUseException(new PackageVersion("4.5.0"), ["Game Studio"]);

        Assert.Equal($"Can't uninstall Stride 4.5.0: these programs still run from it:{Environment.NewLine} - Game Studio{Environment.NewLine}Close them and try again.", exception.Message);
    }
}
