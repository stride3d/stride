// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stride.Core.Assets.Editor.Avalonia.Tests.Helpers;
using Stride.Core.Assets.Editor.Avalonia.Views;
using Stride.Core.Presentation.Quantum.ViewModels;

namespace Stride.Core.Assets.Editor.Avalonia.Tests;

/// <summary>
/// The list of check boxes that edits a flags enum in the property grid.
/// </summary>
public sealed class FlagEnumEditorTests
{
    [AvaloniaFact]
    public void ACheckBoxShowsAndTogglesItsFlag()
    {
        var holder = new SampleObject { Flags = FlagsEnum.One };
        var (window, node, list) = OpenList(holder, nameof(SampleObject.Flags));
        CheckBox Box(FlagsEnum flag) => BoxOf(list, flag);

        Assert.Equal((true, false), (Box(FlagsEnum.One).IsChecked, Box(FlagsEnum.Two).IsChecked));

        Click(Box(FlagsEnum.Two));
        Assert.Equal(FlagsEnum.One | FlagsEnum.Two, holder.Flags);
        Assert.Equal((true, true), (Box(FlagsEnum.One).IsChecked, Box(FlagsEnum.Two).IsChecked));

        Click(Box(FlagsEnum.One));
        Assert.Equal(FlagsEnum.Two, holder.Flags);

        // A value set elsewhere (undo, the None button) shows in the open list
        node.NodeValue = FlagsEnum.None;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((false, false), (Box(FlagsEnum.One).IsChecked, Box(FlagsEnum.Two).IsChecked));

        Click(Box(FlagsEnum.One));
        Assert.Equal(FlagsEnum.One, holder.Flags);
        window.Close();
    }

    [AvaloniaFact]
    public void ScrollingALongListKeepsTheFlags()
    {
        var holder = new LongFlagsObject { Flags = LongFlagsEnum.Flag1 };
        var (window, _, list) = OpenList(holder, nameof(LongFlagsObject.Flags));

        Click(BoxOf(list, LongFlagsEnum.Flag0));
        AssertFlags(LongFlagsEnum.Flag0 | LongFlagsEnum.Flag1);

        ScrollTo(LongFlagsEnum.Flag31);
        Click(BoxOf(list, LongFlagsEnum.Flag31));
        AssertFlags(LongFlagsEnum.Flag0 | LongFlagsEnum.Flag1 | LongFlagsEnum.Flag31);

        ScrollTo(LongFlagsEnum.Flag0);
        AssertFlags(LongFlagsEnum.Flag0 | LongFlagsEnum.Flag1 | LongFlagsEnum.Flag31);
        window.Close();

        // One flag at a time, so that the items at both ends come in and out of view
        void ScrollTo(LongFlagsEnum target)
        {
            var flags = list.Items.Cast<LongFlagsEnum>();
            foreach (var flag in target == LongFlagsEnum.Flag0 ? flags.Reverse() : flags)
            {
                list.ScrollIntoView(flag);
                Dispatcher.UIThread.RunJobs();
            }
        }

        void AssertFlags(LongFlagsEnum expected)
        {
            Assert.Equal(expected, holder.Flags);
            foreach (var container in list.GetRealizedContainers())
            {
                var flag = (LongFlagsEnum)list.ItemFromContainer(container)!;
                Assert.Equal((flag, expected.HasFlag(flag)), (flag, BoxOf(list, flag).IsChecked));
            }
        }
    }

    private static (Window Window, NodeViewModel Node, ListBox List) OpenList(object holder, string member)
    {
        DefaultProviders.Register();
        var node = new NodeViewModelContext().MemberOf(holder, member);
        var window = new Window { Width = 400, Height = 400, Content = new ContentControl { Content = node, ContentTemplate = PropertyViewHelper.EditorProviders } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<ToggleButton>().Single().IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        return (window, node, window.GetVisualDescendants().OfType<Popup>().Single().Child!.GetVisualDescendants().OfType<ListBox>().Single());
    }

    private static CheckBox BoxOf(ListBox list, Enum flag) => list.ContainerFromItem(flag)!.GetVisualDescendants().OfType<CheckBox>().Single();

    private static void Click(CheckBox box)
    {
        var top = TopLevel.GetTopLevel(box)!;
        var point = box.TranslatePoint(new Point(8, box.Bounds.Height / 2), top)!.Value;
        top.MouseDown(point, MouseButton.Left);
        top.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
}

/// <summary>
/// More flags than the list shows at once.
/// </summary>
[Flags]
public enum LongFlagsEnum : uint
{
    None = 0,
    Flag0 = 1u << 0, Flag1 = 1u << 1, Flag2 = 1u << 2, Flag3 = 1u << 3,
    Flag4 = 1u << 4, Flag5 = 1u << 5, Flag6 = 1u << 6, Flag7 = 1u << 7,
    Flag8 = 1u << 8, Flag9 = 1u << 9, Flag10 = 1u << 10, Flag11 = 1u << 11,
    Flag12 = 1u << 12, Flag13 = 1u << 13, Flag14 = 1u << 14, Flag15 = 1u << 15,
    Flag16 = 1u << 16, Flag17 = 1u << 17, Flag18 = 1u << 18, Flag19 = 1u << 19,
    Flag20 = 1u << 20, Flag21 = 1u << 21, Flag22 = 1u << 22, Flag23 = 1u << 23,
    Flag24 = 1u << 24, Flag25 = 1u << 25, Flag26 = 1u << 26, Flag27 = 1u << 27,
    Flag28 = 1u << 28, Flag29 = 1u << 29, Flag30 = 1u << 30, Flag31 = 1u << 31,
}

public sealed class LongFlagsObject
{
    public LongFlagsEnum Flags { get; set; }
}
