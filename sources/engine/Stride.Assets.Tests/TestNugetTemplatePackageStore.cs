// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using NuGet.Common;
using NuGet.Protocol;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Packages;
using Xunit;
using static Stride.Assets.Tests.TemplatePackageFixtures;

namespace Stride.Assets.Tests;

/// <summary>
/// <see cref="NugetTemplatePackageStore"/> over fake NuGet calls: what it reads from a source's listing, and how it reports
/// a failed download or a clashing package file. The calls themselves (NugetStore) need the machine's NuGet settings;
/// the end-to-end test of the CLI runs them against temporary NuGet folders.
/// </summary>
public sealed class TestNugetTemplatePackageStore : IDisposable
{
    private const string Feed = "https://feed.example/v3/index.json";

    private readonly string folder = Directory.CreateTempSubdirectory("stride-nuget-template-store-tests").FullName;
    private readonly List<string> uninstalled = [];

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private NugetServerPackage InSource(string id, string version, string source = Feed, string tags = "stride-template games", string? marker = "4.5.0")
    {
        var sourceFolder = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
        var file = WriteNupkg(sourceFolder, id, version, tags: tags, marker: marker);
        return new NugetServerPackage(new LocalPackageSearchMetadata(LocalFolderUtility.GetPackage(new Uri(file), NullLogger.Instance)), source);
    }

    private NugetTemplatePackageStore Store(
        IEnumerable<NugetServerPackage>? sources = null,
        bool downloads = true,
        PackageFileAddition addition = PackageFileAddition.Added)
        => new(
            getAllInstalled: () => [],
            localFolderSources: () => [],
            findSourcePackagesById: (_, _) => Task.FromResult(sources ?? []),
            download: (_, _, _, _, _) => Task.FromResult(downloads),
            addFile: (_, _, _, _) => Task.FromResult(addition),
            uninstall: packages =>
            {
                uninstalled.AddRange(packages.Select(package => $"{package.Id} {package.Version}"));
                return Task.CompletedTask;
            });

    [Fact]
    public async Task FindInSourcesReadsTheListingOfEachVersion()
    {
        var store = Store([InSource("Foo.Templates", "1.0.0"), InSource("Foo.Templates", "2.0.0-beta1", marker: "4.6.0")]);

        var found = await store.FindInSourcesAsync("Foo.Templates", CancellationToken.None);

        Assert.Equal(2, found.Count);
        var first = found[0];
        Assert.Equal("Foo.Templates", first.Id);
        Assert.Equal(new PackageVersion("1.0.0"), first.Version);
        Assert.Equal("Color-Rise", first.Authors);
        Assert.Equal("MIT", first.License);
        Assert.Equal("Templates for the tests", first.Description);
        Assert.True(first.HasTemplateTag);
        Assert.Equal(new PackageVersion("4.5.0"), first.MarkerFloor);
        Assert.Equal(Feed, first.Origin);
        Assert.Null(first.FilePath);
        Assert.Equal(new PackageVersion("4.6.0"), found[1].MarkerFloor);
    }

    [Fact]
    public async Task FindInSourcesLeavesTheTypeAndTheContentsToTheDownload()
    {
        var found = Assert.Single(await Store([InSource("Foo.Templates", "1.0.0")]).FindInSourcesAsync("Foo.Templates", CancellationToken.None));

        // A source's listing has no package type and no file list: TemplatePackageInstaller.FindByIdAsync reads them from the download
        Assert.Null(found.IsTemplatePackage);
        Assert.Null(found.GameTemplates);
        Assert.Null(found.AssetPacks);
    }

    [Fact]
    public async Task FindInSourcesKeepsOneEntryForAVersionThatTwoSourcesList()
    {
        var store = Store([InSource("Foo.Templates", "1.0.0"), InSource("Foo.Templates", "1.0.0", source: "https://mirror.example/v3/index.json")]);

        var found = Assert.Single(await store.FindInSourcesAsync("Foo.Templates", CancellationToken.None));

        Assert.Equal(Feed, found.Origin);
    }

    [Theory]
    [InlineData("stride-template games", true)]
    [InlineData("games;Stride-Template", true)]
    [InlineData("games templates", false)]
    public async Task FindInSourcesReadsTheTagFromAnyListOfTags(string tags, bool tagged)
    {
        var found = Assert.Single(await Store([InSource("Foo.Templates", "1.0.0", tags: tags)]).FindInSourcesAsync("Foo.Templates", CancellationToken.None));

        Assert.Equal(tagged, found.HasTemplateTag);
    }

    [Fact]
    public async Task FindInSourcesOfAnUnmarkedPackageHasNoMarker()
    {
        var found = Assert.Single(await Store([InSource("Foo.Templates", "1.0.0", marker: null)]).FindInSourcesAsync("Foo.Templates", CancellationToken.None));

        Assert.Null(found.MarkerFloor);
    }

    [Fact]
    public async Task ADownloadTheSourceCannotServeFailsWithTheIdTheVersionAndTheSource()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store(downloads: false).DownloadAsync("Foo.Templates", new PackageVersion("1.0.0"), Feed, Path.Combine(folder, "foo.nupkg"), CancellationToken.None));

        Assert.Equal($"Foo.Templates 1.0.0 could not be downloaded from {Feed}.", error.Message);
    }

    [Fact]
    public async Task ADownloadTheSourceServesSucceeds()
        => await Store().DownloadAsync("Foo.Templates", new PackageVersion("1.0.0"), Feed, Path.Combine(folder, "foo.nupkg"), CancellationToken.None);

    [Theory]
    [InlineData(PackageFileAddition.Added)]
    [InlineData(PackageFileAddition.AlreadyInstalled)]
    public async Task AddingAFileThatIsNewOrAlreadyInstalledSucceeds(PackageFileAddition addition)
        => await Store(addition: addition).AddFileAsync("Foo.Templates", new PackageVersion("1.0.0"), Path.Combine(folder, "foo.nupkg"), CancellationToken.None);

    [Fact]
    public async Task AddingAFileOverOtherContentFailsAndSaysToRemoveFirst()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store(addition: PackageFileAddition.InstalledWithOtherContent).AddFileAsync("Foo.Templates", new PackageVersion("1.0.0"), Path.Combine(folder, "foo.nupkg"), CancellationToken.None));

        Assert.Equal("Foo.Templates 1.0.0 is installed already, with other content. Remove it first to add this file.", error.Message);
    }

    [Fact]
    public async Task UninstallingAPackageTheStoreDoesNotHoldUninstallsNothing()
    {
        await Store().UninstallAsync([Candidate("Foo.Templates", "1.0.0")], CancellationToken.None);

        Assert.Empty(uninstalled);
    }

    [Fact]
    public void AnEmptyStoreHasNothingInstalled()
        => Assert.Empty(Store().GetInstalled());
}
