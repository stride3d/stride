// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System.Reflection;
using Stride.Assets.Editor.Preview;
using Stride.Assets.Editor.Tests.Helpers;
using Stride.Assets.Editor.ViewModels.Preview;
using Stride.Assets.Models;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Reflection;
using Stride.Editor.Annotations;
using Stride.Editor.Preview;
using Stride.Rendering;

namespace Stride.Assets.Editor.Tests;

/// <summary>
/// The Model preview forces a LOD level and shows the Screen size and the drawn level.
/// </summary>
public sealed class ModelPreviewViewModelTests
{
    [Fact]
    public async Task ThereIsAnOptionPerLevelAfterAutoAndAutoIsSelected()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true);
        var viewModel = Attach(fixture, out var preview);

        preview.UpdateViewModelLod!(State(3, [0.5f, 0.2f], screenSize: 0.5f, drawnLevel: 0));

        Assert.Equal(4, viewModel.LevelOptions.Count);
        Assert.Equal(0, viewModel.SelectedLevelOption);
        Assert.True(viewModel.HasLod);
        Assert.True(viewModel.HasLevelChoice);
    }

    [Fact]
    public async Task AModelWithOneLevelShowsItsScreenSizeAndHasLodOnlyWithACullSize()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true);
        var viewModel = Attach(fixture, out var preview);

        preview.UpdateViewModelLod!(State(1, [], screenSize: 0.5f, drawnLevel: 0));

        Assert.NotNull(viewModel.ScreenSizeText);
        Assert.False(viewModel.HasLod);
        Assert.False(viewModel.HasLevelChoice);
        Assert.Null(viewModel.Hint);

        preview.UpdateViewModelLod!(State(1, [0.1f], screenSize: 0.01f, drawnLevel: -1));

        Assert.True(viewModel.HasLod);
        Assert.False(viewModel.HasLevelChoice);
    }

    [Theory]
    [InlineData(1, new float[0], false, null)]
    [InlineData(1, new[] { 0f }, false, null)]
    [InlineData(1, new[] { 0.1f }, true, null)]
    [InlineData(1, new[] { 0.5f, 0.1f }, true, "2 entries for 1 level: the extra entry is ignored")]
    [InlineData(3, new[] { 0.5f, 0.2f, 0f }, false, null)]
    [InlineData(3, new[] { 0.5f, 0.2f, 0.1f }, true, null)]
    [InlineData(3, new[] { 0.5f, 0.2f }, false, "Level 2 has no entry, so there is no Cull size")]
    [InlineData(3, new[] { 0.5f }, false, "Level 2 is never drawn, as level 1 has no Screen size")]
    [InlineData(3, new float[0], false, "Levels 1 to 2 are never drawn, as level 0 has no Screen size")]
    [InlineData(3, new[] { 0.5f, 0f, 0.1f }, false, "Level 2 is never drawn, as level 1 has no Screen size")]
    [InlineData(2, new[] { 0.5f, 0.2f, 0.1f, 0.05f }, true, "4 entries for 2 levels: the extra entries are ignored")]
    [InlineData(2, new[] { 0f, 0.2f, 0.1f }, false, "Level 1 is never drawn, as level 0 has no Screen size. 3 entries for 2 levels: the extra entry is ignored")]
    public async Task TheHintAndTheCullSizeFollowTheEntriesOfTheLevels(int levelCount, float[] screenSizes, bool hasCullSize, string? hint)
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true);
        var viewModel = Attach(fixture, out var preview);
        var state = State(levelCount, screenSizes, screenSize: 0.5f, drawnLevel: 0);

        preview.UpdateViewModelLod!(state);

        Assert.Equal(hasCullSize, state.HasCullSize);
        Assert.Equal(levelCount > 1 || hasCullSize, viewModel.HasLod);
        Assert.Equal(hint, viewModel.Hint);
    }

    [Fact]
    public async Task ALodModelHasAPreviewWithTheLodControlsOfTheModelPreview()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true);
        var plugins = fixture.ServiceProvider.Get<IAssetsPluginService>();

        var preview = AssemblyRegistry.GetScanTypes(typeof(ModelPreview).Assembly, typeof(IAssetPreview))
            .Single(x => x.GetCustomAttribute<AssetPreviewAttribute>()?.AssetType == typeof(LodModelAsset));

        Assert.Equal(typeof(ModelPreviewViewModel), plugins.GetPreviewViewModelType(preview));
        // A preview reads its asset as the type argument of its base: another asset type would throw in the preview game
        var baseType = preview;
        while (!baseType.IsGenericType || baseType.GetGenericTypeDefinition() != typeof(AssetPreview<>))
            baseType = baseType.BaseType!;
        Assert.True(baseType.GetGenericArguments()[0].IsAssignableFrom(typeof(LodModelAsset)));
    }

    private static ModelPreviewLodState State(int levelCount, float[] screenSizes, float screenSize, int drawnLevel)
    {
        var lods = screenSizes.Select(x => new ModelLod { ScreenSize = x }).ToList();
        return ModelPreviewLodState.Create(levelCount, lods, screenSize, drawnLevel);
    }

    private static ModelPreviewViewModel Attach(AssetsSessionFixture fixture, out ModelPreview preview)
    {
        var viewModel = new ModelPreviewViewModel(fixture.Session);
        preview = new ModelPreview();
        viewModel.AttachPreview(preview);
        return viewModel;
    }
}
