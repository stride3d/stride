// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Cli.Core;
using Stride.Core;
using Stride.Core.Packages;
using Xunit;

namespace Stride.Cli.Tests;

// Which packages of their own version an install from a run takes from the run, in a fake download folder.
public sealed class OwnVersionPackagesTests : IDisposable
{
    private static readonly PackageVersion RunVersion = new("4.4.5");

    private readonly string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Stride.Cli.Tests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private (PackageName Name, string Path) Package(string id, string version)
    {
        var path = Path.Combine(folder, $"{id}.{version}.nupkg");
        File.WriteAllText(path, "");
        return (new PackageName(id, new PackageVersion(version)), path);
    }

    [Fact]
    public async Task KeepNewOwnVersionPackages_TakesOnlyTheNewNumbersFromTheRun()
    {
        var engine = Package("Stride.Engine", "4.4.5");
        var installed = Package("Stride.Templates.Samples", "4.4.4");
        var published = Package("Stride.CrashReporter", "5.1.0");
        var created = Package("Stride.Templates.Games.Starters", "4.4.6");

        var kept = await StrideVersionManager.KeepNewOwnVersionPackages([engine, installed, published, created], RunVersion,
            name => name.Id == "Stride.Templates.Samples",
            name => Task.FromResult(name.Id == "Stride.CrashReporter"));

        Assert.Equal([created.Name], kept);
        Assert.True(File.Exists(engine.Path));
        Assert.False(File.Exists(installed.Path));
        Assert.False(File.Exists(published.Path));
        Assert.True(File.Exists(created.Path));
    }

    [Fact]
    public async Task KeepNewOwnVersionPackages_NeverAsksAboutThePackagesOfTheRunVersion()
    {
        var engine = Package("Stride.Engine", "4.4.5");

        var kept = await StrideVersionManager.KeepNewOwnVersionPackages([engine], RunVersion,
            _ => throw new InvalidOperationException("Asked whether it is installed"),
            _ => throw new InvalidOperationException("Asked whether it is published"));

        Assert.Empty(kept);
        Assert.True(File.Exists(engine.Path));
    }
}
