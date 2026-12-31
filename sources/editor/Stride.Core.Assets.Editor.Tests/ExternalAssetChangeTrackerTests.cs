// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Diagnostics;

namespace Stride.Core.Assets.Editor.Tests;

/// <summary>
/// The tracker of the asset files changed outside of the editor, when the watch of their folder failed and started again.
/// </summary>
public sealed class ExternalAssetChangeTrackerTests
{
    [Fact]
    public async Task TheAssetFilesChangedWhileTheWatchHadFailedAreBroughtIntoTheSession()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"), ("Stone", "stone"));
        var session = fixture.Session;
        var watcher = new LosingDirectoryWatcher();
        session.ExternalAssetChanges!.Dispose();
        session.ExternalAssetChanges = new ExternalAssetChangeTracker(session, watcher);
        var assetFolder = Path.Combine(fixture.Directory, EditorSessionFixture.PackageName, "Assets");
        var wood = session.GetAssetByUrl(EditorSessionFixture.Url("Wood"))!;

        // The watcher reports none of these changes
        var woodFile = fixture.ReadAsset("Wood");
        woodFile.Value = "oak";
        AssetFileSerializer.Save(Path.Combine(assetFolder, "Wood.sdtesteditor"), woodFile, null);
        AssetFileSerializer.Save(Path.Combine(assetFolder, "Pine.sdtesteditor"), new TestEditorAsset { Value = "pine" }, null);
        watcher.RaiseChangesMissed(assetFolder);

        await ExclusiveDispatcherService.WaitUntilAsync(() => ((TestEditorAsset)wood.Asset).Value == "oak", "the reload of the changed asset");
        await ExclusiveDispatcherService.WaitUntilAsync(() => session.GetAssetByUrl(EditorSessionFixture.Url("Pine")) is not null, "the new asset");
        Assert.False(wood.IsDirty);
        Assert.Equal("stone", ((TestEditorAsset)session.GetAssetByUrl(EditorSessionFixture.Url("Stone"))!.Asset).Value);
    }

    [Fact]
    public async Task AssetFilesWrittenByTheEditorAreAdded()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var session = fixture.Session;
        var pine = WriteAsset(fixture, "Pine", new TestEditorAsset { Value = "pine" });
        var fir = WriteAsset(fixture, "Trees/Tall/Fir", new TestEditorAsset { Value = "fir" });
        var undoCount = session.UndoRedoService!.RetrieveAllTransactions().Count();

        var added = await fixture.OnUiThreadAsync(() => session.AddAssetFilesAsync([pine, fir]));

        Assert.Equal([pine, fir], added.Select(x => x.Path));
        Assert.All(added, x => Assert.Null(x.Error));
        Assert.Equal([session.GetAssetByUrl(EditorSessionFixture.Url("Pine")), session.GetAssetByUrl(EditorSessionFixture.Url("Trees/Tall/Fir"))], added.Select(x => x.Asset));
        Assert.Equal(["pine", "fir"], added.Select(x => ((TestEditorAsset)x.Asset!.Asset).Value));
        Assert.All(added, x => Assert.False(x.Asset!.IsDirty));
        Assert.Equal(undoCount, session.UndoRedoService.RetrieveAllTransactions().Count());
    }

    [Fact]
    public async Task AssetsAreAddedAfterTheAssetsTheyDeriveFrom()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var pine = new TestEditorAsset { Value = "pine" };
        var pineFile = WriteAsset(fixture, "Pine", pine);
        var firFile = WriteAsset(fixture, "Fir", new TestEditorAsset { Value = "pine", Archetype = new AssetReference(pine.Id, EditorSessionFixture.Url("Pine")) });

        var added = await fixture.OnUiThreadAsync(() => fixture.Session.AddAssetFilesAsync([firFile, pineFile]));

        // In the order of the files, whatever the order they are added in
        Assert.Equal([firFile, pineFile], added.Select(x => x.Path));
        Assert.All(added, x => Assert.Null(x.Error));
        Assert.NotNull(added[0].Asset!.PropertyGraph!.RootNode[nameof(TestEditorAsset.Value)].BaseNode);
    }

    [Fact]
    public async Task TheWatcherAndTheCallDoNotClash()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var session = fixture.Session;
        var watcher = new LosingDirectoryWatcher();
        session.ExternalAssetChanges!.Dispose();
        session.ExternalAssetChanges = new ExternalAssetChangeTracker(session, watcher);
        var assetFolder = AssetFolder(fixture);
        var messages = new ConcurrentQueue<ILogMessage>();
        GlobalLogger.GlobalMessageLogged += messages.Enqueue;
        try
        {
            // The names are the ones of this test only: the other tests of the process log their own
            var larch = WriteAsset(fixture, "ClashLarch", new TestEditorAsset { Value = "larch" });
            var cedar = WriteAsset(fixture, "Clash/ClashCedar", new TestEditorAsset { Value = "cedar" });
            watcher.RaiseChangesMissed(assetFolder);
            var added = await fixture.OnUiThreadAsync(() => session.AddAssetFilesAsync([larch, cedar]));
            Assert.All(added, x => Assert.NotNull(x.Asset));

            File.SetLastWriteTimeUtc(larch, DateTime.UtcNow.AddMinutes(1));
            File.SetLastWriteTimeUtc(cedar, DateTime.UtcNow.AddMinutes(1));
            // The watcher's changes are processed in turn: the second one is, once the third is
            foreach (var next in new[] { "NextOne", "NextTwo" })
            {
                WriteAsset(fixture, next, new TestEditorAsset());
                watcher.RaiseChangesMissed(assetFolder);
                await ExclusiveDispatcherService.WaitUntilAsync(() => session.GetAssetByUrl(EditorSessionFixture.Url(next)) is not null, "the asset " + next);
            }

            Assert.Equal(["ClashCedar", "ClashLarch", "NextOne", "NextTwo", "Wood"], session.AllAssets.Select(x => Path.GetFileName(x.Url)).Order(StringComparer.Ordinal));
            Assert.All(added, x => Assert.Same(x.Asset, session.GetAssetById(x.Asset!.Id)));
            Assert.All(added, x => Assert.False(x.Asset!.IsDirty));
            Assert.DoesNotContain(messages, x => x.Text.Contains("Clash", StringComparison.Ordinal));
        }
        finally
        {
            GlobalLogger.GlobalMessageLogged -= messages.Enqueue;
        }
    }

    [Fact]
    public async Task AFileThatCannotBeReadIsReported()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var broken = Path.Combine(AssetFolder(fixture), "Broken.sdtesteditor");
        File.WriteAllText(broken, "this is not: [an asset");
        var pine = WriteAsset(fixture, "Pine", new TestEditorAsset { Value = "pine" });
        var missing = Path.Combine(AssetFolder(fixture), "Missing.sdtesteditor");

        var added = await fixture.OnUiThreadAsync(() => fixture.Session.AddAssetFilesAsync([broken, pine, missing]));

        Assert.Equal([broken, pine, missing], added.Select(x => x.Path));
        Assert.Null(added[0].Asset);
        Assert.False(string.IsNullOrWhiteSpace(added[0].Error));
        Assert.True(File.Exists(broken));
        Assert.Same(fixture.Session.GetAssetByUrl(EditorSessionFixture.Url("Pine")), added[1].Asset);
        Assert.Null(added[1].Error);
        Assert.Null(added[2].Asset);
        Assert.False(string.IsNullOrWhiteSpace(added[2].Error));
        Assert.Equal(2, fixture.Session.AllAssets.Count());
    }

    [Fact]
    public async Task AFileWithAnIdOfTheSessionIsRefused()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var copy = Path.Combine(AssetFolder(fixture), "Copy.sdtesteditor");
        File.Copy(Path.Combine(AssetFolder(fixture), "Wood.sdtesteditor"), copy);

        var added = Assert.Single(await fixture.OnUiThreadAsync(() => fixture.Session.AddAssetFilesAsync([copy])));

        Assert.Null(added.Asset);
        Assert.Contains(EditorSessionFixture.Url("Wood"), added.Error);
        Assert.Single(fixture.Session.AllAssets);
    }

    [Fact]
    public async Task AnAddedAssetDeletedBeforeTheFirstSaveIsDeletedFromTheDisk()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var pine = WriteAsset(fixture, "Pine", new TestEditorAsset { Value = "pine" });

        await fixture.OnUiThreadAsync(async () =>
        {
            var added = Assert.Single(await fixture.Session.AddAssetFilesAsync([pine]));
            Assert.True(await fixture.Assets.DeleteContent([added.Asset!], skipConfirmation: true));
            Assert.True(await fixture.Session.SaveSessionAsync());
        });

        Assert.Equal(["Wood.sdtesteditor"], fixture.AssetFiles());
    }

    [Fact]
    public async Task AnAddedAssetRenamedBeforeTheFirstSaveHasOneFile()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var pine = WriteAsset(fixture, "Pine", new TestEditorAsset { Value = "pine" });

        await fixture.OnUiThreadAsync(async () =>
        {
            var added = Assert.Single(await fixture.Session.AddAssetFilesAsync([pine]));
            added.Asset!.Name = "MyPine";
            Assert.True(await fixture.Session.SaveSessionAsync());
        });

        Assert.Equal(["MyPine.sdtesteditor", "Wood.sdtesteditor"], fixture.AssetFiles());
        Assert.Equal("pine", fixture.ReadAsset("MyPine").Value);
    }

    [Fact]
    public async Task AFileOutsideTheAssetFoldersIsRefused()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var path = Path.Combine(fixture.Directory, "Elsewhere.sdtesteditor");
        AssetFileSerializer.Save(path, new TestEditorAsset(), null);

        var added = Assert.Single(await fixture.OnUiThreadAsync(() => fixture.Session.AddAssetFilesAsync([path])));

        Assert.Null(added.Asset);
        Assert.Contains(path, added.Error);
    }

    private static string AssetFolder(EditorSessionFixture fixture) => Path.Combine(fixture.Directory, EditorSessionFixture.PackageName, "Assets");

    private static string WriteAsset(EditorSessionFixture fixture, string location, Asset asset)
    {
        var path = Path.Combine([AssetFolder(fixture), .. (location + ".sdtesteditor").Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AssetFileSerializer.Save(path, asset, null);
        return path;
    }
}
