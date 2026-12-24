// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Assets.Editor.Tests.Helpers;
using Stride.Assets.Models;
using Stride.Core.IO;
using Stride.Core.Presentation.Quantum.ViewModels;

namespace Stride.Assets.Editor.Tests;

/// <summary>
/// The property grid of the Model asset edits the Screen size thresholds of its LOD levels and its Cull size.
/// </summary>
public sealed class ModelLodRowTests
{
    [Fact]
    public async Task EditingAThresholdWritesItToTheAssetAndUndoRestoresIt()
    {
        var model = new ModelAsset { Source = new UFile("model.fbx") };
        model.LodScreenSizes.Add(0.5f);
        model.LodScreenSizes.Add(0.25f);
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true, ("Model", model));
        var asset = (ModelAsset)fixture.Asset("Model").Asset;
        var root = await fixture.PropertiesOf(fixture.Asset("Model"));

        root.GetChild(nameof(ModelAsset.LodScreenSizes))!.Children.ElementAt(1).NodeValue = 0.1f;

        Assert.Equal([0.5f, 0.1f], asset.LodScreenSizes);
        fixture.Session.UndoRedoService.Undo();
        Assert.Equal([0.5f, 0.25f], asset.LodScreenSizes);
    }

    [Fact]
    public async Task EditingTheCullSizeWritesItToTheAsset()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true,
            ("Model", new ModelAsset { Source = new UFile("model.fbx") }));
        var asset = (ModelAsset)fixture.Asset("Model").Asset;
        var root = await fixture.PropertiesOf(fixture.Asset("Model"));

        root.GetChild(nameof(ModelAsset.CullScreenSize))!.NodeValue = 0.02f;

        Assert.Equal(0.02f, asset.CullScreenSize);
    }
}
