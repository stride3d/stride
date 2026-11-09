// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Reflection;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Presentation.Services;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Reflection;

namespace Stride.Core.Assets.Editor.Tests;

public sealed class TestSessionOpening
{
    [Fact]
    public async Task OpeningAPackageLoadsItsAssets()
    {
        await using var fixture = await EditorSessionFixture.OpenWithMSBuildAsync(("Textures/Wood", "wood"), ("Textures/Stone", "stone"), ("Models/Tree", "tree"));
        var session = fixture.Session;

        Assert.False(fixture.Result.HasErrors, fixture.Log);
        Assert.Empty(fixture.Dialogs.Messages);
        Assert.Same(session, SessionViewModel.Instance);

        var package = Assert.Single(session.LocalPackages);
        Assert.Equal(EditorSessionFixture.PackageName, package.Name);
        Assert.True(package.IsEditable);
        Assert.Equal(["Stone", "Tree", "Wood"], session.AllAssets.Select(x => x.Name).Order());
        Assert.Equal([EditorSessionFixture.Url("Models/Tree"), EditorSessionFixture.Url("Textures/Stone"), EditorSessionFixture.Url("Textures/Wood")], session.AllAssets.Select(x => x.Url).Order());
        Assert.All(session.AllAssets, asset => Assert.IsType<TestEditorAsset>(asset.Asset));
        Assert.False(session.IsDirty);
        Assert.Single(fixture.Dialogs.ProgressWindows);
    }

    [Fact]
    public async Task TheAssetCollectionIsTheMainViewOfTheSession()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"), ("Models/Tree", "tree"));
        var session = fixture.Session;

        Assert.IsAssignableFrom<IAssetCollectionViewModel>(session.AssetCollection);
        Assert.True(session.AssetCollection.IsMainView);
        Assert.Same(session, session.AssetCollection.Session);
        // Nothing is listed until a location is selected
        Assert.Equal(0, session.AssetCollection.AssetCount);
        fixture.SelectPackageRecursively();
        Assert.Equal(2, session.AssetCollection.AssetCount);
        Assert.Equal(session.AllAssets.OrderBy(x => x.Name), session.AssetCollection.Assets.OrderBy(x => x.Name));
        Assert.Same(session.AssetCollection, ((ISessionViewModel)session).ActiveAssetView);
        Assert.Same(session.AssetCollection.AssetViewProperties, session.AssetViewProperties);
    }

    [Fact]
    public async Task TheEditorCollectionIsSeparateFromTheAssetCollection()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var session = fixture.Session;

        Assert.IsAssignableFrom<IAssetEditorsManager>(session.EditorCollection);
        Assert.Empty(session.EditorCollection.Editors);
        Assert.Null(session.EditorCollection.ActiveEditor);

        // No plugin provides an editor for the test asset: opening it does nothing
        session.EditorCollection.OpenAssetEditor(session.AllAssets.Single());

        Assert.Empty(session.EditorCollection.Editors);
        Assert.Null(session.EditorCollection.ActiveEditor);
    }

    [Fact]
    public async Task TheSessionServicesAreRegisteredInTheProvider()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));

        var undoRedo = fixture.Session.ServiceProvider.Get<IUndoRedoService>();
        Assert.Same(undoRedo, fixture.Session.UndoRedoService);
        Assert.Equal(200, undoRedo.Capacity);
        Assert.False(undoRedo.CanUndo);
        Assert.NotNull(fixture.Session.ServiceProvider.TryGet<ICopyPasteService>());
        Assert.NotNull(fixture.Session.ServiceProvider.TryGet<SelectionService>());
        Assert.NotNull(fixture.Session.ServiceProvider.TryGet<UserDocumentationService>());
        Assert.Empty(fixture.Session.ActionHistory.Transactions);
    }

    [Fact]
    public async Task SavingWritesTheModifiedAssets()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var asset = fixture.Session.AllAssets.Single();

        using (var transaction = fixture.Session.UndoRedoService!.CreateTransaction())
        {
            ((TestEditorAsset)asset.Asset).Value = "oak";
            asset.AssetItem.IsDirty = true;
            fixture.Session.UndoRedoService.SetName(transaction, "Edit");
        }

        Assert.True(await fixture.Session.SaveSessionAsync());
        Assert.Equal("oak", fixture.ReadAsset("Textures/Wood").Value);
        Assert.False(fixture.Session.IsDirty);
    }

    [Fact]
    public async Task ClosingTheSessionStopsWhatItRunsInTheBackground()
    {
        var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var packageSession = fixture.Session.PackageSession;
        // The session follows the changes of the source files of its assets, with a file watcher and a thread, once it has read
        // the file version cache in the background
        Assert.True(SpinWait.SpinUntil(() => packageSession.SourceTracker.EnableTracking, TimeSpan.FromSeconds(30)));

        await fixture.DisposeAsync();

        Assert.True(fixture.Session.BackgroundWork.IsCompletedSuccessfully);
        Assert.False(packageSession.SourceTracker.EnableTracking);
    }

    [Fact]
    public async Task AFailedOpenDestroysTheSessionItMade()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await EditorSessionFixture.OpenAsync(readOnly: false, ("Broken", new TestFailingAsset())));
        Assert.Contains(TestFailingAssetViewModel.Error, exception.Message, StringComparison.Ordinal);

        // The session view model was made before the view model of its asset failed: it no longer follows the asset assemblies
        var session = Assert.IsType<SessionViewModel>(TestFailingAssetViewModel.LastSession);
        Assert.DoesNotContain(Handlers(nameof(AssemblyRegistry.AssemblyRegistered)), x => x.Target == session);
        Assert.DoesNotContain(Handlers(nameof(AssemblyRegistry.AssemblyUnregistered)), x => x.Target == session);
    }

    private static Delegate[] Handlers(string eventName)
        => ((Delegate?)typeof(AssemblyRegistry).GetField(eventName, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null))?.GetInvocationList() ?? [];
}
