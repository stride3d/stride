// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Assets.Editor.Tests.Helpers;
using Stride.Assets.Models;
using Stride.Core;
using Stride.Core.Assets.Editor.Quantum.NodePresenters.Commands;
using Stride.Core.Assets.Editor.Quantum.NodePresenters.Keys;
using Stride.Core.IO;
using Stride.Core.Presentation.Quantum.ViewModels;
using Stride.Rendering;

namespace Stride.Assets.Editor.Tests;

/// <summary>
/// The property grid of the Model, Prefab model and LOD model assets edits the Screen size of their LOD levels.
/// </summary>
public sealed class ModelLodRowTests
{
    [Fact]
    public async Task EditingAThresholdWritesItToTheAssetAndUndoRestoresIt()
    {
        var model = new ModelAsset { Source = new UFile("model.fbx") };
        model.Lods.Add(new ModelLod { ScreenSize = 0.5f });
        model.Lods.Add(new ModelLod { ScreenSize = 0.25f });
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("Model", model));
        var asset = (ModelAsset)fixture.Asset("Model").Asset;
        var root = await fixture.PropertiesOf(fixture.Asset("Model"));

        root.GetChild(nameof(ModelAsset.Lods))!.Children.ElementAt(1).GetChild(InlineData.InlinedProperty)!.NodeValue = 0.1f;

        Assert.Equal([0.5f, 0.1f], asset.Lods.Select(x => x.ScreenSize));
        fixture.Session.UndoRedoService.Undo();
        Assert.Equal([0.5f, 0.25f], asset.Lods.Select(x => x.ScreenSize));
    }

    [Fact]
    public async Task TheRowsAreNamedAfterTheirLevelsAndTheLastOneIsTheCullSize()
    {
        var model = new ModelAsset { Source = new UFile("model.fbx") };
        model.Lods.Add(new ModelLod { ScreenSize = 0.5f });
        model.Lods.Add(new ModelLod { ScreenSize = 0.25f });
        model.Lods.Add(new ModelLod());
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("Model", model));
        var root = await fixture.PropertiesOf(fixture.Asset("Model"));

        var lods = root.GetChild(nameof(ModelAsset.Lods))!;

        Assert.Equal("LOD levels", lods.DisplayName);
        Assert.Equal(["Level 0", "Level 1", "Level 2 (Cull size if last level)"], lods.Children.Select(x => x.DisplayName));
    }

    [Fact]
    public async Task AddingAndRemovingAnEntryMovesTheCullSizeToTheNewLastRow()
    {
        var model = new ModelAsset { Source = new UFile("model.fbx") };
        model.Lods.Add(new ModelLod { ScreenSize = 0.5f });
        model.Lods.Add(new ModelLod { ScreenSize = 0.25f });
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("Model", model));
        var root = await fixture.PropertiesOf(fixture.Asset("Model"));
        var lods = root.GetChild(nameof(ModelAsset.Lods))!;

        lods.GetCommand(AddNewItemCommand.CommandName)!.Execute(null);

        Assert.Equal(["Level 0", "Level 1", "Level 2 (Cull size if last level)"], lods.Children.Select(x => x.DisplayName));

        lods.Children.Last().GetCommand(RemoveItemCommand.CommandName)!.Execute(null);

        Assert.Equal(["Level 0", "Level 1 (Cull size if last level)"], lods.Children.Select(x => x.DisplayName));
    }

    [Fact]
    public async Task AddingAnEntryInTheGridAddsSettingsAndNotNull()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true,
            ("Model", new ModelAsset { Source = new UFile("model.fbx") }));
        var asset = (ModelAsset)fixture.Asset("Model").Asset;
        var root = await fixture.PropertiesOf(fixture.Asset("Model"));

        root.GetChild(nameof(ModelAsset.Lods))!.GetCommand(AddNewItemCommand.CommandName)!.Execute(null);

        Assert.NotNull(Assert.Single(asset.Lods));
    }

    [Fact]
    public async Task TheRowsOfAPrefabModelAreTheSameAsThoseOfAModel()
    {
        var prefabModel = new PrefabModelAsset();
        prefabModel.Lods.Add(new ModelLod { ScreenSize = 0.5f });
        prefabModel.Lods.Add(new ModelLod());
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("PrefabModel", prefabModel));
        var root = await fixture.PropertiesOf(fixture.Asset("PrefabModel"));

        var lods = root.GetChild(nameof(PrefabModelAsset.Lods))!;

        Assert.Equal("LOD levels", lods.DisplayName);
        Assert.Equal(["Level 0", "Level 1 (Cull size if last level)"], lods.Children.Select(x => x.DisplayName));
        Assert.All(lods.Children, x => Assert.Equal(0f, x.GetChild(InlineData.InlinedProperty)!.AssociatedData[NumericData.Minimum]));
    }

    [Fact]
    public async Task TheRowsOfALodModelAreNamedAsThoseOfAModel()
    {
        var lodModel = new LodModelAsset();
        lodModel.Levels.Add(new LodModelLevel { ScreenSize = 0.5f });
        lodModel.Levels.Add(new LodModelLevel());
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("LodModel", lodModel));
        var root = await fixture.PropertiesOf(fixture.Asset("LodModel"));

        var levels = root.GetChild(nameof(LodModelAsset.Levels))!;

        Assert.Equal("LOD levels", levels.DisplayName);
        Assert.Equal(["Level 0", "Level 1 (Cull size)"], levels.Children.Select(x => x.DisplayName));
        Assert.All(levels.Children, x => Assert.Equal(0f, x.GetChild(nameof(LodModelLevel.ScreenSize))!.AssociatedData[NumericData.Minimum]));
    }

    [Fact]
    public async Task AddingAndRemovingALevelOfALodModelRenamesItsRows()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("LodModel", new LodModelAsset()));
        var asset = (LodModelAsset)fixture.Asset("LodModel").Asset;
        var root = await fixture.PropertiesOf(fixture.Asset("LodModel"));
        var levels = root.GetChild(nameof(LodModelAsset.Levels))!;

        levels.GetCommand(AddNewItemCommand.CommandName)!.Execute(null);
        levels.GetCommand(AddNewItemCommand.CommandName)!.Execute(null);

        Assert.Equal(2, asset.Levels.Count);
        Assert.All(asset.Levels, Assert.NotNull);
        Assert.Equal(["Level 0", "Level 1 (Cull size)"], levels.Children.Select(x => x.DisplayName));

        levels.Children.Last().GetCommand(RemoveItemCommand.CommandName)!.Execute(null);

        Assert.Equal(["Level 0 (Cull size)"], levels.Children.Select(x => x.DisplayName));
    }

    [Fact]
    public async Task TheRowsOfALodModelAreExpandedByDefaultWithTheAddedOnes()
    {
        var lodModel = new LodModelAsset();
        lodModel.Levels.Add(new LodModelLevel());
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("LodModel", lodModel));
        var root = await fixture.PropertiesOf(fixture.Asset("LodModel"));
        var levels = root.GetChild(nameof(LodModelAsset.Levels))!;

        levels.GetCommand(AddNewItemCommand.CommandName)!.Execute(null);

        Assert.Equal(2, levels.Children.Count);
        Assert.All(levels.Children, x => Assert.Equal(ExpandRule.Once, x.AssociatedData[DisplayData.AutoExpandRule]));
    }

    [Fact]
    public async Task TheScreenSizeOfARowIsNeverNegative()
    {
        var model = new ModelAsset { Source = new UFile("model.fbx") };
        model.Lods.Add(new ModelLod { ScreenSize = 0.5f });
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("Model", model));
        var root = await fixture.PropertiesOf(fixture.Asset("Model"));

        var row = root.GetChild(nameof(ModelAsset.Lods))!.Children.Single();

        Assert.Equal(0f, row.GetChild(InlineData.InlinedProperty)!.AssociatedData[NumericData.Minimum]);
    }
}
