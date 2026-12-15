// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Editor.Tests.Helpers;

namespace Stride.Core.Assets.Editor.Tests;

public sealed class TestClearArchetype
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoOfClearArchetypeLinksTheAssetToItsArchetypeAgain(bool archetypeIsInSession)
    {
        var archetype = new TestEditorAsset { Value = "Base" };
        var derived = new TestEditorAsset { Value = "Base", Archetype = new AssetReference(archetype.Id, "Base") };
        (string, Asset)[] assets = archetypeIsInSession ? [("Base", archetype), ("Derived", derived)] : [("Derived", derived)];
        await using var fixture = await EditorSessionFixture.OpenAsync(readOnly: false, assets);
        var asset = fixture.Session.AllAssets.Single(x => x.Name == "Derived");
        var value = asset.PropertyGraph.RootNode[nameof(TestEditorAsset.Value)];

        fixture.OnUiThread(() =>
        {
            asset.AssetCommands.Single(x => x.DisplayName == "Clear archetype").Command.Execute();
            fixture.Session.UndoRedoService!.Undo();
        });

        Assert.Equal(archetype.Id, asset.Asset.Archetype?.Id);
        Assert.Equal(archetypeIsInSession, value.BaseNode is not null);
        Assert.Equal(!archetypeIsInSession, value.IsBaseMissing);
    }
}
