// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Packaging.Signing;
using NuGet.Versioning;
using Stride.Core.Packages;
using Xunit;

namespace Stride.Launcher.Tests;

/// <summary>
/// <see cref="NugetStore.MirrorLocalPackageAsync"/> shares the global packages folder with the restores of other processes.
/// </summary>
public sealed class NugetStoreMirrorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "stride-mirror-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PackageIdentity identity = new("Stride.MirrorTest", NuGetVersion.Parse("1.0.0"));
    private readonly string source;
    private readonly string packages;
    private readonly VersionFolderPathResolver resolver;

    public NugetStoreMirrorTests()
    {
        source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        resolver = new VersionFolderPathResolver(packages);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    [Fact]
    public async Task PackageBeingExtractedIsCompletedUnderTheLockNotDeleted()
    {
        var nupkg = WritePackage("content");
        // Another process extracting the package: its folder has no hash yet, and it holds NuGet's lock of the package
        var partialFile = Path.Combine(resolver.GetInstallPath(identity.Id, identity.Version), "extracting.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(partialFile)!);
        File.WriteAllText(partialFile, "");

        Task? mirror = null;
        await ConcurrencyUtilities.ExecuteWithFileLockedAsync(resolver.GetPackageFilePath(identity.Id, identity.Version), async _ =>
        {
            mirror = Mirror(nupkg);
            await Task.WhenAny(mirror, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.False(mirror.IsCompleted, "The mirror must wait for the lock of the package.");
            Assert.True(File.Exists(partialFile), "The folder of a package being extracted must stay.");
            return true;
        }, CancellationToken.None);

        await mirror!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(File.Exists(resolver.GetHashPath(identity.Id, identity.Version)));
        Assert.Equal("content", ReadContent());
    }

    [Fact]
    public async Task OlderBuildOfTheSameVersionIsReplaced()
    {
        await Mirror(WritePackage("old"));
        File.SetLastWriteTimeUtc(resolver.GetHashPath(identity.Id, identity.Version), DateTime.UtcNow.AddHours(-1));

        await Mirror(WritePackage("new"));

        Assert.Equal("new", ReadContent());
    }

    [Fact]
    public async Task ExtractedCopyAsNewAsTheSourceIsKept()
    {
        await Mirror(WritePackage("first"));
        var nupkg = WritePackage("second");
        File.SetLastWriteTimeUtc(nupkg, DateTime.UtcNow.AddHours(-1));

        await Mirror(nupkg);

        Assert.Equal("first", ReadContent());
    }

    [Fact]
    public async Task NewerCopyOfTheInstalledNupkgIsTheSamePackage()
    {
        var nupkg = WritePackage("content");
        await Mirror(nupkg);
        var hashPath = resolver.GetHashPath(identity.Id, identity.Version);
        File.SetLastWriteTimeUtc(hashPath, DateTime.UtcNow.AddHours(-1));
        var hashTime = File.GetLastWriteTimeUtc(hashPath);

        await Mirror(nupkg);

        Assert.Equal(hashTime, File.GetLastWriteTimeUtc(hashPath));
    }

    [Fact]
    public async Task OlderBuildInUseKeepsItsCompleteCopy()
    {
        await Mirror(WritePackage("old"));
        File.SetLastWriteTimeUtc(resolver.GetHashPath(identity.Id, identity.Version), DateTime.UtcNow.AddHours(-1));
        var nupkg = WritePackage("new");

        // A program runs from the package
        using (new FileStream(Path.Combine(resolver.GetInstallPath(identity.Id, identity.Version), "content", "file.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Mirror(nupkg);

        Assert.True(File.Exists(resolver.GetNupkgMetadataPath(identity.Id, identity.Version)));
        Assert.Equal("old", ReadContent());
        await Mirror(nupkg);
        Assert.Equal("new", ReadContent());
    }

    [Fact]
    public async Task NupkgOfAnotherPackageWithTheSameFileNameIsNotExtracted()
    {
        await Mirror(WritePackage("Stride.MirrorTest"));
        // Stride.MirrorTest.1.0.0.nupkg is also the name of Stride.MirrorTest.1 0.0
        var nupkg = WritePackage("Stride.MirrorTest.1", new PackageIdentity("Stride.MirrorTest.1", NuGetVersion.Parse("0.0")));
        File.SetLastWriteTimeUtc(nupkg, DateTime.UtcNow.AddHours(1));

        await Mirror(nupkg);

        Assert.Equal("Stride.MirrorTest", ReadContent());
    }

    private Task Mirror(string nupkg)
        => NugetStore.MirrorLocalPackageAsync(source, identity, nupkg, packages, ClientPolicyContext.GetClientPolicy(NullSettings.Instance, NullLogger.Instance), NullLogger.Instance, CancellationToken.None);

    private string ReadContent() => File.ReadAllText(Path.Combine(resolver.GetInstallPath(identity.Id, identity.Version), "content", "file.txt"));

    private string WritePackage(string content, PackageIdentity? packageIdentity = null)
    {
        packageIdentity ??= identity;
        var contentFile = Path.Combine(root, "file.txt");
        File.WriteAllText(contentFile, content);
        var builder = new PackageBuilder { Id = packageIdentity.Id, Version = packageIdentity.Version, Description = "Test package" };
        builder.Authors.Add("Stride");
        builder.Files.Add(new PhysicalPackageFile { SourcePath = contentFile, TargetPath = "content/file.txt" });
        var nupkg = Path.Combine(source, $"{packageIdentity.Id}.{packageIdentity.Version}.nupkg");
        using (var stream = File.Create(nupkg))
            builder.Save(stream);
        return nupkg;
    }
}
