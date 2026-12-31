// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Stride.Core.Presentation.Avalonia.Controls;
using Stride.Core.Presentation.Quantum.ViewModels;
using Stride.GameStudio.Avalonia.Tests.Helpers;
using Stride.GameStudio.Avalonia.Views;
using ArrowPath = Avalonia.Controls.Shapes.Path;

namespace Stride.GameStudio.Avalonia.Tests;

/// <summary>
/// The arrows that expand a property or an item of a tree take the clicks around them, not only the clicks on the few pixels
/// of the arrow.
/// </summary>
public sealed class ExpandArrowTests
{
    private const string AssetLocation = "Asset";

    [AvaloniaFact]
    public async Task AClickBesideTheArrowOfAPropertyExpandsIt()
    {
        using var fixture = await ShellSessionFixture.OpenAsync((AssetLocation, new NestedPropertiesAsset()));
        var window = new Window { Width = 500, Height = 600, Content = new PropertyGridView { DataContext = fixture.Session.ActiveProperties } };
        await window.ShowAsync();
        try
        {
            fixture.Session.AssetCollection.SelectAssets([fixture.Asset(AssetLocation)]);
            await AssertClicksAroundTheArrowExpandAsync(window, nameof(NestedPropertiesAsset.Outer), x: 8, y: 9);
            // A nested property: its arrow is indented
            Item(window, nameof(NestedPropertiesAsset.Outer)).IsExpanded = true;
            await AssertClicksAroundTheArrowExpandAsync(window, nameof(NestedPropertiesOuter.Inner), x: 8, y: 9);
        }
        finally
        {
            await window.CloseAsync();
        }
    }

    [AvaloniaFact]
    public async Task AClickBesideTheArrowOfAComponentExpandsIt()
    {
        await using var scene = await SceneTreeDropTests.OpenSceneAsync();
        scene.Editor.SelectedContent.Clear();
        scene.Editor.SelectedContent.Add(scene.Entity("Box"));

        await AssertClicksAroundTheArrowExpandAsync(scene.Window, x => x.NodeValue is Stride.Engine.TransformComponent, x: 8, y: 8);
    }

    [AvaloniaFact]
    public async Task AClickBesideTheArrowOfATreeItemExpandsIt()
    {
        await using var scene = await SceneTreeDropTests.OpenSceneAsync();
        var row = scene.Row("Parent");
        var arrow = row.GetVisualDescendants().OfType<ToggleButton>().First(x => x.Name == "PART_ExpandCollapseChevron");
        // The height of a row doesn't depend on its arrow: Child has none
        Assert.Equal(scene.Header("Child").Height, scene.Header("Parent").Height);

        foreach (var offset in new Point[] { new(0, 0), new(-14, 0), new(14, 0), new(0, -9), new(0, 9) })
        {
            row.IsExpanded = false;
            await WindowTestHelper.PumpAsync();
            await ClickAsync(scene.Window, Center(arrow, scene.Window) + offset);
            Assert.True(row.IsExpanded, $"A click at {offset} from the arrow did not expand the item.");
        }
    }

    private static Task AssertClicksAroundTheArrowExpandAsync(Window window, string member, double x, double y)
    {
        return AssertClicksAroundTheArrowExpandAsync(window, node => node.Name == member, x, y);
    }

    /// <summary>
    /// Clicks the arrow of a property, then at the given distances of its middle on each side: each click expands the property.
    /// </summary>
    private static async Task AssertClicksAroundTheArrowExpandAsync(Window window, Func<NodeViewModel, bool> property, double x, double y)
    {
        var item = await ShowItemAsync(window, property);
        foreach (var offset in new Point[] { new(0, 0), new(-x, 0), new(x, 0), new(0, -y), new(0, y) })
        {
            item.IsExpanded = false;
            await WindowTestHelper.PumpAsync();
            // The arrow of the property itself, not of a nested one
            var arrow = item.GetVisualDescendants().OfType<ArrowPath>().First(path => path.IsEffectivelyVisible && path.Name == "Up_Arrow");
            await ClickAsync(window, Center(arrow, window) + offset);
            Assert.True(item.IsExpanded, $"A click at {offset} from the arrow did not expand the property.");
        }
    }

    private static async Task<PropertyViewItem> ShowItemAsync(Window window, Func<NodeViewModel, bool> property)
    {
        await WindowTestHelper.WaitUntilAsync(() => TryItem(window, property) is not null, "the property");
        // Settle: a second generation would replace the properties
        await Task.Delay(200);
        await WindowTestHelper.PumpAsync();
        var item = TryItem(window, property)!;
        item.BringIntoView();
        await WindowTestHelper.PumpAsync();
        return item;
    }

    private static PropertyViewItem? TryItem(Window window, Func<NodeViewModel, bool> property)
    {
        return window.GetVisualDescendants().OfType<PropertyViewItem>().FirstOrDefault(x => x.IsEffectivelyVisible && x.DataContext is NodeViewModel node && property(node));
    }

    private static PropertyViewItem Item(Window window, string member)
    {
        return TryItem(window, x => x.Name == member) ?? throw new InvalidOperationException($"No property {member}.");
    }

    private static Point Center(Control control, Window window)
    {
        return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("The control is not in the window.");
    }

    private static async Task ClickAsync(Window window, Point position)
    {
        // The tooltip of the control could cover the pointer and take the press
        ToolTip.SetServiceEnabled(window, false);
        try
        {
            window.MouseMove(position);
            window.MouseDown(position, MouseButton.Left);
            window.MouseUp(position, MouseButton.Left);
        }
        finally
        {
            window.ClearValue(ToolTip.ServiceEnabledProperty);
        }
        await WindowTestHelper.PumpAsync();
    }
}
