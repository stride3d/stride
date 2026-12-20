// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Stride.Assets.Materials;
using Stride.Assets.Sprite;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.GameStudio.Avalonia.Tests.Helpers;
using Stride.GameStudio.Avalonia.Views;
using Stride.Core.Assets.Presentation.ViewModels;

namespace Stride.GameStudio.Avalonia.Tests;

/// <summary>
/// The tiles of the asset view: folders and assets, each with its thumbnail on a dark backdrop, its name and its type;
/// an asset also has the badge of its build status. The "*" of unsaved changes is checked by <see cref="SessionSaveTests"/>.
/// </summary>
public sealed class AssetViewTileTests
{
    [AvaloniaFact]
    public async Task TheFoldersAndTheAssetsOfTheLocationHaveTiles()
    {
        var (fixture, window) = await OpenAsync(("Materials/Ground", new MaterialAsset()), ("Sheet", new SpriteSheetAsset()));
        using (fixture)
        {
            try
            {
                var assets = fixture.Session.AssetCollection;
                assets.DisplayAssetMode = DisplayAssetMode.AssetAndFolderInSelectedFolder;
                assets.SelectedLocations.Clear();
                assets.SelectedLocations.Add(fixture.Package.AssetMountPoint);
                await WindowTestHelper.PumpAsync();

                var list = AssetList(window);
                Assert.Equal(["Materials", "Sheet"], list.Items.Cast<ISessionObjectViewModel>().Select(x => x.Name));

                var folder = Tile(list, "Materials");
                Assert.Equal("Folder", TypeText(folder));
                Assert.Empty(folder.GetVisualDescendants().OfType<Button>());

                var sheet = Tile(list, "Sheet");
                Assert.Equal(fixture.Asset("Sheet").TypeDisplayName, TypeText(sheet));
                Assert.Single(sheet.GetVisualDescendants().OfType<Button>(), x => x.Classes.Contains("buildStatus"));

                // The thumbnails, white icons for most assets, are on something dark whatever the theme: the backdrop of the
                // thumbnail, or the card of the tile under it
                foreach (var tile in new[] { folder, sheet })
                {
                    var backdrop = tile.GetVisualDescendants().OfType<Border>().Single(x => x.Classes.Contains("tileThumbnail"));
                    var behind = backdrop.GetSelfAndVisualAncestors().Select(Background).OfType<ISolidColorBrush>().First(x => x.Color.A == 255).Color;
                    Assert.True((0.299 * behind.R + 0.587 * behind.G + 0.114 * behind.B) / 255 < 0.3, $"A thumbnail is on {behind}.");
                }
            }
            finally
            {
                await window.CloseAsync();
            }
        }
    }

    [AvaloniaFact]
    public async Task TheBuildStatusBadgeShowsAndTogglesTheRootState()
    {
        var (fixture, window) = await OpenAsync(("Sheet", new SpriteSheetAsset()));
        using (fixture)
        {
            try
            {
                var sheet = fixture.Asset("Sheet");
                fixture.Session.AssetCollection.SelectAssets([sheet]);
                await WindowTestHelper.PumpAsync();
                var tile = Tile(AssetList(window), "Sheet");
                var badge = tile.GetVisualDescendants().OfType<Button>().Single(x => x.Classes.Contains("buildStatus"));
                var wasRoot = sheet.Dependencies.IsBuiltAsRoot;
                Assert.Equal(wasRoot, VisibleStatus(badge) == "ImageAssetIsRoot");

                // A click on the badge includes the selected asset as root, or removes it
                badge.Command!.Execute(badge.CommandParameter);
                await WindowTestHelper.WaitUntilAsync(() => sheet.Dependencies.IsBuiltAsRoot != wasRoot, "the root state");
                await WindowTestHelper.PumpAsync();

                Assert.Equal(!wasRoot, VisibleStatus(badge) == "ImageAssetIsRoot");
            }
            finally
            {
                await window.CloseAsync();
            }
        }
    }

    private static async Task<(ShellSessionFixture Fixture, MainWindow Window)> OpenAsync(params (string Location, Asset Asset)[] assets)
    {
        var fixture = ShellSessionFixture.Create(assets);
        var window = new MainWindow { DataContext = fixture.Main };
        await window.ShowAsync();
        Assert.True(await fixture.Main.OpenSession(fixture.PackagePath));
        await WindowTestHelper.PumpAsync();
        return (fixture, window);
    }

    private static ListBox AssetList(MainWindow window) => window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "AssetList");

    /// <summary>
    /// The tile of the item with the given name.
    /// </summary>
    private static StackPanel Tile(ListBox list, string name)
    {
        var item = list.Items.Cast<ISessionObjectViewModel>().Single(x => x.Name == name);
        var container = list.ContainerFromItem(item) ?? throw new InvalidOperationException($"No container for {name}");
        return container.GetVisualDescendants().OfType<StackPanel>().First(x => x.Classes.Contains("tile"));
    }

    private static IBrush? Background(Visual visual) => visual switch
    {
        Border border => border.Background,
        Panel panel => panel.Background,
        global::Avalonia.Controls.Presenters.ContentPresenter presenter => presenter.Background,
        global::Avalonia.Controls.Primitives.TemplatedControl control => control.Background,
        _ => null,
    };

    private static string? TypeText(StackPanel tile) => tile.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Classes.Contains("tileType")).Text;

    /// <summary>
    /// The key of the image the build status badge shows.
    /// </summary>
    private static string? VisibleStatus(Button badge)
    {
        var images = badge.GetVisualDescendants().OfType<Image>().Where(x => x.IsVisible).ToList();
        var image = Assert.Single(images);
        // The icon of the image, which the dark theme shows with converted colors
        var icon = image.GetBaseValue(Image.SourceProperty).GetValueOrDefault();
        foreach (var key in new[] { "ImageAssetIsRoot", "ImageAssetIsIndirectlyIncluded", "ImageAssetIsOverridden", "ImageAssetIsExcluded" })
        {
            if (badge.TryFindResource(key, out var resource) && ReferenceEquals(resource, icon))
                return key;
        }
        return null;
    }
}
