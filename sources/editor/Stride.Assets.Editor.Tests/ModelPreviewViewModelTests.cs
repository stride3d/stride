// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Assets.Editor.Preview;
using Stride.Assets.Editor.Tests.Helpers;
using Stride.Assets.Editor.ViewModels.Preview;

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

        preview.UpdateViewModelLod!(new ModelPreviewLodState(LevelCount: 3, ThresholdCount: 2, HasCullSize: false, ScreenSize: 0.5f, DrawnLevel: 0));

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

        preview.UpdateViewModelLod!(new ModelPreviewLodState(LevelCount: 1, ThresholdCount: 0, HasCullSize: false, ScreenSize: 0.5f, DrawnLevel: 0));

        Assert.NotNull(viewModel.ScreenSizeText);
        Assert.False(viewModel.HasLod);
        Assert.False(viewModel.HasLevelChoice);
        Assert.Null(viewModel.Hint);

        preview.UpdateViewModelLod!(new ModelPreviewLodState(LevelCount: 1, ThresholdCount: 0, HasCullSize: true, ScreenSize: 0.01f, DrawnLevel: -1));

        Assert.True(viewModel.HasLod);
        Assert.False(viewModel.HasLevelChoice);
    }

    [Theory]
    [InlineData(3, 2, false)]
    [InlineData(2, 3, false)]
    [InlineData(3, 1, true)]
    [InlineData(4, 0, true)]
    public async Task ThereIsAHintWhenALevelHasNoThreshold(int levelCount, int thresholdCount, bool hasHint)
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true);
        var viewModel = Attach(fixture, out var preview);

        preview.UpdateViewModelLod!(new ModelPreviewLodState(levelCount, thresholdCount, HasCullSize: false, ScreenSize: 0.5f, DrawnLevel: 0));

        Assert.Equal(hasHint, viewModel.Hint != null);
    }

    private static ModelPreviewViewModel Attach(AssetsSessionFixture fixture, out ModelPreview preview)
    {
        var viewModel = new ModelPreviewViewModel(fixture.Session);
        preview = new ModelPreview();
        viewModel.AttachPreview(preview);
        return viewModel;
    }
}
