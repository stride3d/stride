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
    public async Task TheLevelOptionsAreAutoAndOnePerLevelAndAutoIsSelected()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true);
        var viewModel = new ModelPreviewViewModel(fixture.Session);

        viewModel.UpdateLod(new ModelPreviewLodState(LevelCount: 3, ThresholdCount: 2, HasCullSize: false, ScreenSize: 0.5f, DrawnLevel: 0));

        Assert.Equal(["Auto", "Level 0", "Level 1", "Level 2"], viewModel.LevelOptions);
        Assert.Equal(0, viewModel.SelectedLevelOption);
        Assert.True(viewModel.HasLod);
        Assert.True(viewModel.HasLevelChoice);
    }

    [Fact]
    public async Task AModelWithOneLevelHasNoLevelChoiceAndNoLodWithoutACullSize()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true);
        var viewModel = new ModelPreviewViewModel(fixture.Session);

        viewModel.UpdateLod(new ModelPreviewLodState(LevelCount: 1, ThresholdCount: 0, HasCullSize: false, ScreenSize: 0.5f, DrawnLevel: 0));

        Assert.False(viewModel.HasLod);
        Assert.False(viewModel.HasLevelChoice);

        viewModel.UpdateLod(new ModelPreviewLodState(LevelCount: 1, ThresholdCount: 0, HasCullSize: true, ScreenSize: 0.01f, DrawnLevel: -1));

        Assert.True(viewModel.HasLod);
        Assert.False(viewModel.HasLevelChoice);
        Assert.Equal("Culled", viewModel.DrawnLevelText);
    }

    [Fact]
    public async Task ALevelCanBeSelectedBeforeThePreviewIsAttached()
    {
        await using var fixture = await AssetsSessionFixture.OpenAsync(initializeEditor: true);
        var viewModel = new ModelPreviewViewModel(fixture.Session);
        viewModel.UpdateLod(new ModelPreviewLodState(LevelCount: 3, ThresholdCount: 2, HasCullSize: false, ScreenSize: 0.5f, DrawnLevel: 0));

        viewModel.SelectedLevelOption = 2;

        Assert.Equal(2, viewModel.SelectedLevelOption);
    }

    [Theory]
    [InlineData(3, 2, null)]
    [InlineData(2, 3, null)]
    [InlineData(3, 1, "3 levels, 1 threshold: level 2 is never drawn")]
    [InlineData(4, 0, "4 levels, 0 thresholds: levels 1 to 3 are never drawn")]
    public void TheHintNamesTheLevelsWithoutAThreshold(int levelCount, int thresholdCount, string? expected)
    {
        Assert.Equal(expected, ModelPreviewViewModel.GetHint(levelCount, thresholdCount));
    }

    [Theory]
    [InlineData(0.25f, "0.250")]
    [InlineData(1.5f, "1.500")]
    [InlineData(float.PositiveInfinity, "camera inside the bounds")]
    public void TheScreenSizeIsShownWithThreeDecimals(float screenSize, string expected)
    {
        Assert.Equal(expected, ModelPreviewViewModel.FormatScreenSize(screenSize));
    }
}
