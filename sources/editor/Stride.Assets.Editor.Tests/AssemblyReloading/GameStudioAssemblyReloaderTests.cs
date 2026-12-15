// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Assets.Editor.AssemblyReloading;
using Stride.Assets.Editor.Tests.Helpers;
using Stride.Assets.Entities;
using Stride.Assets.Models;
using Stride.Assets.Presentation.ViewModels;
using Stride.Core.Assets;
using Stride.Core.Assets.Quantum;
using Stride.Core.Diagnostics;
using Stride.Engine;

namespace Stride.Assets.Editor.Tests.AssemblyReloading;

/// <summary>
/// A game assembly reloaded in the editor's process: the live objects of its types take the types of the new copy and keep
/// their values, and the reload is undone and redone as one change.
/// </summary>
public sealed class GameStudioAssemblyReloaderTests
{
    [Fact]
    public async Task AComponentOfAReloadedAssemblyTakesTheNewTypeAndKeepsItsValues()
    {
        await using var probe = new ProbeAssemblies();
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: false, [("MainScene", new SceneAsset())]);
        Assert.False(fixture.Result.HasErrors, fixture.Log);
        var loadedAssembly = probe.LoadFirstVersion(fixture);

        var component = (EntityComponent)Activator.CreateInstance(loadedAssembly.Assembly!.GetType(ProbeAssemblies.TypeName)!)!;
        component.GetType().GetField("Speed")!.SetValue(component, 7);
        AddEntity(fixture, "MainScene", new Entity("Probe") { component });

        var undoRedo = fixture.Session.UndoRedoService;
        var log = new LoggerResult();
        using (undoRedo.CreateTransaction())
        {
            GameStudioAssemblyReloader.Reload(fixture.Session, log, () => { }, () => { }, new() { [loadedAssembly] = probe.SecondVersionPath });
        }
        Assert.DoesNotContain(log.Messages, x => x.Type >= LogMessageType.Warning);

        var reloaded = ProbeComponent(fixture);
        Assert.Same(loadedAssembly.Assembly, reloaded.GetType().Assembly);
        Assert.NotSame(probe.FirstVersion, reloaded.GetType().Assembly);
        Assert.NotNull(reloaded.GetType().GetField("Range"));
        Assert.Equal(7, reloaded.GetType().GetField("Speed")!.GetValue(reloaded));
        Assert.Equal(component.Id, reloaded.Id);

        undoRedo.Undo();
        var undone = ProbeComponent(fixture);
        Assert.Same(probe.FirstVersion, undone.GetType().Assembly);
        Assert.Same(probe.FirstVersion, loadedAssembly.Assembly);
        Assert.Equal(7, undone.GetType().GetField("Speed")!.GetValue(undone));

        undoRedo.Redo();
        var redone = ProbeComponent(fixture);
        Assert.NotSame(probe.FirstVersion, redone.GetType().Assembly);
        Assert.Equal(7, redone.GetType().GetField("Speed")!.GetValue(redone));
    }

    [Fact]
    public async Task APolymorphicMemberOfAReloadedAssemblyTakesTheNewType()
    {
        await using var probe = new ProbeAssemblies();
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: false, [("Model", new ProceduralModelAsset())]);
        Assert.False(fixture.Result.HasErrors, fixture.Log);
        var loadedAssembly = probe.LoadFirstVersion(fixture);

        var model = Activator.CreateInstance(loadedAssembly.Assembly!.GetType(ProbeAssemblies.ModelTypeName)!)!;
        model.GetType().GetField("Size")!.SetValue(model, 7);
        using (fixture.Session.UndoRedoService.CreateTransaction())
        {
            fixture.Asset("Model").PropertyGraph!.RootNode[nameof(ProceduralModelAsset.Type)].Update(model);
        }

        var log = new LoggerResult();
        using (fixture.Session.UndoRedoService.CreateTransaction())
        {
            GameStudioAssemblyReloader.Reload(fixture.Session, log, () => { }, () => { }, new() { [loadedAssembly] = probe.SecondVersionPath });
        }
        Assert.DoesNotContain(log.Messages, x => x.Type >= LogMessageType.Warning);

        var reloaded = ((ProceduralModelAsset)fixture.Asset("Model").Asset).Type;
        Assert.NotNull(reloaded);
        Assert.NotSame(probe.FirstVersion, reloaded.GetType().Assembly);
        Assert.NotNull(reloaded.GetType().GetField("Range"));
        Assert.Equal(7, reloaded.GetType().GetField("Size")!.GetValue(reloaded));
    }

    [Fact]
    public async Task ASessionSavesAfterAReloadWhenAnAssetWasCutAndPasted()
    {
        await using var probe = new ProbeAssemblies();
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: false, [("Character", new PrefabAsset())]);
        Assert.False(fixture.Result.HasErrors, fixture.Log);
        var loadedAssembly = probe.LoadFirstVersion(fixture);
        AddEntity(fixture, "Character", new Entity("Probe") { (EntityComponent)Activator.CreateInstance(loadedAssembly.Assembly!.GetType(ProbeAssemblies.TypeName)!)! });

        // Cut and paste: the pasted copy has the id of the deleted asset, which keeps the objects of the first build
        var cut = fixture.Asset("Character");
        var copy = new AssetItem(cut.AssetItem.Location, AssetCloner.Clone(cut.Asset));
        Assert.Equal(1, fixture.Session.AssetCollection.DeleteAssets([cut]));
        fixture.Package.PasteAssets([copy], null);
        Assert.Equal(cut.Id, fixture.Asset("Character").Id);

        var log = new LoggerResult();
        using (fixture.Session.UndoRedoService.CreateTransaction())
        {
            GameStudioAssemblyReloader.Reload(fixture.Session, log, () => { }, () => { }, new() { [loadedAssembly] = probe.SecondVersionPath });
        }
        Assert.DoesNotContain(log.Messages, x => x.Type >= LogMessageType.Warning);

        Assert.True(await fixture.Session.SaveSessionAsync());
    }

    [Fact]
    public async Task AProjectTheEditorLoadsNowStaysUnloadedWhenTheAssetsCantBeRead()
    {
        await using var probe = new ProbeAssemblies();
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: false, [("MainScene", new SceneAsset())]);
        Assert.False(fixture.Result.HasErrors, fixture.Log);
        var componentType = probe.LoadFirstVersion(fixture).Assembly!.GetType(ProbeAssemblies.TypeName)!;
        AddEntity(fixture, "MainScene", new Entity("Probe") { (EntityComponent)Activator.CreateInstance(componentType)! });

        var loaded = false;
        componentType.GetField(ProbeAssemblies.ThrowsName)!.SetValue(null, true);
        try
        {
            using (fixture.Session.UndoRedoService.CreateTransaction())
            {
                Assert.False(GameStudioAssemblyReloader.Reload(fixture.Session, new LoggerResult(), () => { }, () => { }, new(), () =>
                {
                    loaded = true;
                    return new HashSet<System.Reflection.Assembly>();
                }));
            }
        }
        finally
        {
            componentType.GetField(ProbeAssemblies.ThrowsName)!.SetValue(null, false);
        }
        Assert.False(loaded);
    }

    private static void AddEntity(AssetsSessionFixture fixture, string location, Entity entity)
    {
        var graph = (AssetCompositeHierarchyPropertyGraph<EntityDesign, Entity>)fixture.Asset<EntityHierarchyViewModel>(location).PropertyGraph;
        using (fixture.Session.UndoRedoService.CreateTransaction())
        {
            var design = new EntityDesign(entity);
            graph.AddPartToAsset(new AssetPartCollection<EntityDesign, Entity> { design }, design, null, 0);
        }
    }

    private static EntityComponent ProbeComponent(AssetsSessionFixture fixture)
    {
        var scene = (SceneAsset)fixture.Asset("MainScene").Asset;
        return scene.Hierarchy.Parts.Values.Single().Entity.Components.Single(x => x.GetType().FullName == ProbeAssemblies.TypeName);
    }
}
