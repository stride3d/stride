using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Stride.Assets.Presentation.AssetEditors.EntityHierarchyEditor.ViewModels;
using Stride.Core.Presentation.Collections;
using Stride.Core.Presentation.ViewModels;
using PropertyViewItem = Stride.Core.Presentation.Controls.PropertyViewItem;
using PropertyView = Stride.Core.Presentation.Controls.PropertyView;
using ExpandableItemsControl = Stride.Core.Presentation.Controls.ExpandableItemsControl;
using SceneTree = Stride.Core.Presentation.Controls.TreeView;
using SceneTreeItem = Stride.Core.Presentation.Controls.TreeViewItem;
using Stride.GameStudio.Preview;

internal static class PropertyGridClickChecks
{
    private static readonly ResourceDictionary StrideTheme = new()
    {
        Source = new Uri("/Stride.Core.Presentation.Wpf;component/Themes/ThemeSelector.xaml", UriKind.Relative)
    };
    private sealed class State { public bool Expanded { get; set; } }
    private sealed class Group(params Group[] children) { public Group[] Children { get; } = children; }
    private sealed class DockHost : Border
    {
        public DockHost() => InheritanceBehavior = InheritanceBehavior.SkipToAppNext;
    }
    private static readonly ControlTemplate ItemTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         xmlns:s="clr-namespace:Stride.Core.Presentation.Controls;assembly=Stride.Core.Presentation.Wpf"
                         TargetType="s:PropertyViewItem">
          <StackPanel><ContentPresenter ContentSource="Header"/><ItemsPresenter/></StackPanel>
        </ControlTemplate>
        """);

    public static void Run()
    {
        var view = new PropertyView
        {
            Template = (ControlTemplate)XamlReader.Parse("""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                 TargetType="ItemsControl"><ItemsPresenter/></ControlTemplate>
                """)
        };
        var parent = new PropertyViewItem(view) { Template = ItemTemplate };
        var child = new PropertyViewItem(view) { Template = ItemTemplate };
        var label = new TextBlock { Name = "PropertyNameBlock", Text = "Expandable field" };
        var name = new StackPanel { Name = "PART_Name" };
        name.Children.Add(label);
        var arrow = new ToggleButton { Width = 8, Height = 8, Template = (ControlTemplate)StrideTheme["ExpanderToggleButton"] };
        arrow.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(parent.IsExpanded))
            { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(PropertyViewItem), 1) });
        name.Children.Add(arrow);
        var enabled = new CheckBox { Content = "Enabled" }; name.Children.Add(enabled);
        var rename = new Stride.Core.Presentation.Controls.TextBox { Text = "Rename" }; name.Children.Add(rename);
        var numeric = new Stride.Core.Presentation.Controls.NumericTextBox(); name.Children.Add(numeric);
        var action = new Button { Content = new TextBlock { Text = "Remove" } }; name.Children.Add(action);
        var splitter = new GridSplitter(); name.Children.Add(splitter);
        var drag = new Border { Cursor = Cursors.SizeAll, Child = new TextBlock { Text = "Drag" } }; name.Children.Add(drag);
        var header = new StackPanel(); header.Children.Add(name);
        var value = new TextBlock { Text = "Value" }; header.Children.Add(value);
        parent.Header = header;
        var childLabel = new TextBlock { Name = "HeaderTextBlock", Text = "Nested category" };
        child.Header = childLabel;
        child.Items.Add("Leaf"); parent.Items.Add(child); view.Items.Add(parent);
        var state = new State();
        parent.SetBinding(ExpandableItemsControl.IsExpandedProperty, new Binding(nameof(State.Expanded)) { Source = state, Mode = BindingMode.TwoWay });
        var binding = BindingOperations.GetBindingBase(parent, ExpandableItemsControl.IsExpandedProperty);
        var sceneTree = CreateTree("HierarchyTreeView", view.Template);
        var folderTree = CreateTree("DirectoryTreeView", view.Template);
        var panel = new StackPanel();
        // Match the pixel-scrolling ItemsPresenter inside Stride's PropertyView template.
        view.Template = (ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ItemsControl">
              <ScrollViewer x:Name="InspectorScroll" CanContentScroll="False"><ItemsPresenter/></ScrollViewer>
            </ControlTemplate>
            """);
        view.Height = 120;
        panel.Children.Add(view);
        // The docked hierarchy must work even when shell resources do not reach its buttons.
        panel.Children.Add(new DockHost { Child = sceneTree });
        panel.Children.Add(new DockHost { Child = folderTree });
        var window = new Window { Content = panel, Width = 500, Height = 500, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        window.Show(); window.UpdateLayout();
        try
        {
            using (var behavior = new PropertyGridClicks(window))
            {
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var row = (SceneTreeItem)sceneTree.ItemContainerGenerator.ContainerFromIndex(0);
                var sceneArrow = TreeArrow(row);
                var folderArrow = TreeArrow((SceneTreeItem)folderTree.ItemContainerGenerator.ContainerFromIndex(0));
                CheckArrowGeometry(sceneArrow);
                CheckArrowGeometry(folderArrow);
                CheckArrowGeometry(arrow);
                foreach (bool expanded in new[] { true, false })
                {
                    sceneArrow.SetCurrentValue(ToggleButton.IsCheckedProperty, expanded);
                    if (row.IsExpanded != expanded) throw new Exception("Scene arrow lost its native expansion binding.");
                }
                // Materialize each successive row after installation, as when opening LEVEL and Map Level.
                foreach (var childName in new[] { "LEVEL", "Map Level", "Terrain" })
                {
                    row.Items.Add(childName);
                    TreeArrow(row).SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                    window.UpdateLayout();
                    window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    row = (SceneTreeItem)row.ItemContainerGenerator.ContainerFromIndex(0);
                    var nestedArrow = TreeArrow(row);
                    nestedArrow.Measure(new Size(100, 100));
                    if (nestedArrow.DesiredSize != new Size(16, 16))
                        throw new Exception($"{childName} arrow measured {nestedArrow.DesiredSize}, expected a 16 x 16 click target.");
                }
                row.Items.Add("Garden 4");
                foreach (bool expanded in new[] { true, false, true })
                {
                    TreeArrow(row).SetCurrentValue(ToggleButton.IsCheckedProperty, expanded);
                    if (row.IsExpanded != expanded) throw new Exception("Terrain arrow lost its expansion binding.");
                }
                CheckAltClick(row);
                CheckExplorerAltClick(folderTree, window);
                CheckTreeHeaderScroll(sceneTree, window);
                CheckTreeHeaderScroll(folderTree, window);
                CheckPropertyAltClick(view, window);
                CheckHeaderScroll(view, (ScrollViewer)view.Template.FindName("InspectorScroll", view), window);
                arrow.Measure(new Size(100, 100));
                if (arrow.DesiredSize != new Size(16, 16) || enabled.MinWidth != 0 || enabled.MinHeight != 0)
                    throw new Exception("Only the disclosure button should receive the 16 x 16 click target.");
                if (!Click(label, 1).Handled || !parent.IsExpanded || !state.Expanded)
                    throw new Exception("Single click did not expand the bound native property.");
                if (!Click(label, 2).Handled || parent.IsExpanded || state.Expanded)
                    throw new Exception("Second click did not collapse exactly once.");
                if (BindingOperations.GetBindingBase(parent, ExpandableItemsControl.IsExpandedProperty) != binding)
                    throw new Exception("Click replaced the native expansion binding.");
                foreach (var control in new UIElement[] { arrow, enabled, rename, numeric, (UIElement)action.Content, splitter, drag, value })
                    if (Click(control, 1).Handled || parent.IsExpanded)
                        throw new Exception("Property click intercepted an editor, button, arrow, drag handle or value.");
                if (Click(label, 1, MouseButton.Right).Handled || parent.IsExpanded)
                    throw new Exception("Right-click context menu was intercepted.");
                parent.IsEnabled = false;
                if (Click(label, 1).Handled || parent.IsExpanded) throw new Exception("Disabled property toggled.");
                parent.IsEnabled = true;
                if (!Click(childLabel, 1).Handled || !child.IsExpanded || parent.IsExpanded)
                    throw new Exception("Nested category did not toggle independently.");
                child.Items.Clear();
                if (Click(childLabel, 1).Handled) throw new Exception("Leaf property consumed the click.");
                child.Items.Add("Leaf");
                // Let the real native bubbling handler run after our preview event.
                var preview = Click(label, 2);
                preview.RoutedEvent = Mouse.MouseDownEvent;
                label.RaiseEvent(preview);
                if (!parent.IsExpanded) throw new Exception("Native double-click handler toggled a second time.");
            }
            arrow.Measure(new Size(100, 100));
            if (arrow.DesiredSize != new Size(8, 8)) throw new Exception("Native disclosure size was not restored.");
            if (Click(label, 1).Handled) throw new Exception("Disposed interaction still intercepted input.");
            var native = Args(MouseButton.Left, 2); native.RoutedEvent = Mouse.MouseDownEvent;
            label.RaiseEvent(native);
            if (parent.IsExpanded) throw new Exception("Native double-click behavior was not restored.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS cursor position during inspector and tree expansion/collapse, hierarchy, Solution Explorer and property-grid Alt-click, lazy rows, ordinary reopen, glyph sizing and native controls.");
    }

    private static SceneTree CreateTree(string name, ControlTemplate treeTemplate)
    {
        var template = (ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             xmlns:s="clr-namespace:Stride.Core.Presentation.Controls;assembly=Stride.Core.Presentation.Wpf"
                             TargetType="s:TreeViewItem">
              <StackPanel>
                <ContentPresenter x:Name="content" ContentSource="Header"/>
                <ToggleButton x:Name="Expander" Width="8" Height="8" Template="{DynamicResource TreeExpanderToggleButton}"
                              IsChecked="{Binding IsExpanded, RelativeSource={RelativeSource AncestorType=s:TreeViewItem}}"/>
                <ItemsPresenter x:Name="itemsPresenter" Visibility="Collapsed"/>
              </StackPanel>
              <ControlTemplate.Triggers>
                <Trigger Property="IsExpanded" Value="True"><Setter TargetName="itemsPresenter" Property="Visibility" Value="Visible"/></Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """);
        var style = new Style(typeof(SceneTreeItem));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        var tree = new SceneTree { Name = name, Template = treeTemplate, ItemContainerStyle = style };
        tree.Resources.Add("TreeExpanderToggleButton", StrideTheme["TreeExpanderToggleButton"]);
        tree.Resources.Add(typeof(SceneTreeItem), style);
        tree.Items.Add("Root");
        return tree;
    }

    private static ToggleButton TreeArrow(SceneTreeItem row) => (ToggleButton)row.Template.FindName("Expander", row);

    private static void CheckArrowGeometry(ToggleButton arrow)
    {
        var original = arrow.IsChecked;
        Rect Bounds(bool expanded)
        {
            arrow.SetCurrentValue(ToggleButton.IsCheckedProperty, expanded);
            arrow.UpdateLayout();
            var path = (System.Windows.Shapes.Path)arrow.Template.FindName(expanded ? "Down_Arrow" : "Up_Arrow", arrow);
            if (!path.IsVisible) throw new Exception("Expected the native disclosure glyph to be visible.");
            foreach (double x in new[] { 0.5, 15.5 })
                foreach (double y in new[] { 0.5, 15.5 })
                    HitArrow(arrow, new Point(x, y));
            return path.TransformToAncestor(arrow).TransformBounds(path.RenderedGeometry.Bounds);
        }
        var right = Bounds(false);
        var down = Bounds(true);
        arrow.SetCurrentValue(ToggleButton.IsCheckedProperty, original);
        arrow.UpdateLayout();
        var rightCenter = new Point(right.Left + right.Width / 3, right.Top + right.Height / 2);
        var downCenter = new Point(down.Left + down.Width / 2, down.Top + down.Height / 3);
        const double tolerance = 0.01;
        if (arrow.RenderSize != new Size(16, 16) || right.IsEmpty || down.IsEmpty ||
            Math.Abs(right.Width - 10) > tolerance || Math.Abs(right.Height - 10) > tolerance ||
            Math.Abs(down.Width - 10) > tolerance || Math.Abs(down.Height - 10) > tolerance ||
            (rightCenter - new Point(8, 8)).Length > tolerance || (rightCenter - downCenter).Length > tolerance)
            throw new Exception($"Disclosure size {arrow.DesiredSize}, right bounds {right}, down bounds {down}, centers {rightCenter} and {downCenter}.");
    }

    private static UIElement HitArrow(ToggleButton arrow, Point point)
    {
        var window = Window.GetWindow(arrow);
        if (window.InputHitTest(arrow.TranslatePoint(point, window)) is UIElement hit &&
            (hit == arrow || arrow.IsAncestorOf(hit))) return hit;
        throw new Exception($"Disclosure padding at {point} did not hit the button.");
    }

    private static void CheckTreeHeaderScroll(SceneTree tree, Window window)
    {
        // GameStudio's tree ScrollViewer delegates its pixel offsets to Stride's VirtualizingTreePanel.
        tree.Template = (ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ItemsControl">
              <ScrollViewer x:Name="PART_Scroller" CanContentScroll="True"><ItemsPresenter/></ScrollViewer>
            </ControlTemplate>
            """);
        tree.Height = 120;
        tree.Items.Clear();
        tree.ItemTemplate = new HierarchicalDataTemplate { ItemsSource = new Binding(nameof(EntityHierarchyItemViewModel.Children)) };
        var branch = Folder(Folder(Folder()), Folder(), Folder(), Folder());
        var prefix = Enumerable.Range(0, 32).Select(_ => Folder()).Append(branch).ToArray();
        tree.Items.Add(Folder(prefix));
        tree.Items.Add(Folder());
        void Layout()
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        Layout();
        var root = (SceneTreeItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
        root.SetCurrentValue(SceneTreeItem.IsExpandedProperty, true);
        Layout();
        var row = (SceneTreeItem)root.ItemContainerGenerator.ContainerFromIndex(prefix.Length - 1);
        if (tree.Name == "HierarchyTreeView")
            row.SetBinding(SceneTreeItem.IsExpandedProperty, new Binding(nameof(branch.IsExpanded)) { Source = branch, Mode = BindingMode.TwoWay });
        var scroll = (ScrollViewer)tree.Template.FindName("PART_Scroller", tree);
        var last = (SceneTreeItem)tree.ItemContainerGenerator.ContainerFromIndex(1);
        var arrow = TreeArrow(row);
        void Toggle(bool recursive, bool expected, bool doubleClick = false)
        {
            scroll.ScrollToBottom();
            Layout();
            var point = new Point(arrow.ActualWidth / 2, arrow.ActualHeight / 2);
            var before = arrow.PointToScreen(point);
            double y = arrow.TranslatePoint(point, scroll).Y;
            if (y < 0 || y >= scroll.ActualHeight || scroll.VerticalOffset <= 0)
                throw new Exception($"{tree.Name} disclosure must be visible at the scroll limit.");
            if (doubleClick)
            {
                var click = Click(row, 2);
                click.RoutedEvent = Mouse.MouseDownEvent;
                row.RaiseEvent(click);
            }
            else if (recursive) WithAlt(() => Click(HitArrow(arrow, new Point(1, 8)), 1));
            else
            {
                if (Click(HitArrow(arrow, new Point(1, 8)), 1).Handled) throw new Exception("Native tree arrow click was intercepted.");
                ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(arrow)).Toggle();
            }
            Layout();
            var after = arrow.PointToScreen(point);
            if (row.IsExpanded != expected || (after - before).Length > 1)
                throw new Exception($"{tree.Name} {(recursive ? "Alt" : "ordinary")} toggle moved the arrow from {before} to {after} (expanded {row.IsExpanded}).");
        }
        foreach (bool recursive in new[] { false, true })
        {
            Toggle(recursive, true);
            Toggle(recursive, false);
            // Reopen immediately while blank space is still reserved. The new rows should use it.
            Toggle(recursive, true);
            if (last.Margin.Bottom != 0) throw new Exception($"{tree.Name} kept blank space after reopening.");
            Toggle(recursive, false);
            double offset = scroll.VerticalOffset;
            scroll.ScrollToVerticalOffset(offset - 10);
            Layout();
            if (Math.Abs(scroll.ScrollableHeight - (offset - 10)) > 1)
                throw new Exception($"{tree.Name} kept blank space after upward scrolling.");
            scroll.ScrollToTop();
            Layout();
            if (last.Margin.Bottom != 0) throw new Exception($"{tree.Name} retained its temporary bottom margin.");
        }
        Toggle(false, true, doubleClick: true);
        Toggle(false, false, doubleClick: true);
    }

    private static void CheckHeaderScroll(PropertyView view, ScrollViewer scroll, Window window)
    {
        var label = new TextBlock { Name = "HeaderTextBlock", Text = "Component" };
        var arrow = new ToggleButton { Width = 12, Height = 12 };
        arrow.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(PropertyViewItem.IsExpanded))
            { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(PropertyViewItem), 1) });
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(arrow);
        header.Children.Add(label);
        var row = new PropertyViewItem(view) { Template = ItemTemplate, Header = header, Focusable = true };
        var fields = new Border { Height = 260 };
        fields.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(row.IsExpanded))
            { Source = row, Converter = new BooleanToVisibilityConverter() });
        row.Items.Add(new PropertyViewItem(view) { Template = ItemTemplate, Header = fields });
        var tail = new PropertyViewItem(view) { Template = ItemTemplate, Height = 200 };
        view.Items.Add(row);
        view.Items.Add(tail);
        window.UpdateLayout();
        scroll.ScrollToVerticalOffset(row.TranslatePoint(new Point(), view).Y - 70);
        window.UpdateLayout();
        double offset = scroll.VerticalOffset;
        if (offset <= 0) throw new Exception("Expected a partially scrolled inspector.");
        foreach (bool expanded in new[] { true, false })
        {
            if (!Click(label, 1).Handled || row.IsExpanded != expanded) throw new Exception("Component header did not toggle.");
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            if (scroll.VerticalOffset != offset)
                throw new Exception($"Clicking a component header moved the inspector from {offset} to {scroll.VerticalOffset}.");
        }
        view.Items.Remove(tail);
        // Reaching the end by wheel or End can leave WPF following the bottom as the extent grows.
        label.Text = "Vertices";
        void CheckBottomToggle(FrameworkElement target, Action toggle, bool closeAtBottom = false)
        {
            scroll.ScrollToBottom();
            window.UpdateLayout();
            if (scroll.VerticalOffset != scroll.ScrollableHeight || scroll.ScrollableHeight <= 0)
                throw new Exception("Expected the collapsed Vertices row at the bottom of a scrolled inspector.");
            var point = new Point(target.ActualWidth / 2, target.ActualHeight / 2);
            var before = target.PointToScreen(point);
            toggle();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var after = target.PointToScreen(point);
            if (!row.IsExpanded || (after - before).Length > 1)
                throw new Exception($"Expanding Vertices moved the clicked point from {before} to {after}.");
            // Close the list with its header higher in the viewport than the natural end
            // of the collapsed inspector would allow.
            if (closeAtBottom) scroll.ScrollToBottom();
            else scroll.ScrollToVerticalOffset(scroll.VerticalOffset + 55);
            window.UpdateLayout();
            var clickY = target.TranslatePoint(point, scroll).Y;
            if (clickY < 0 || clickY >= scroll.ActualHeight) throw new Exception("Expected a visible Vertices header.");
            before = target.PointToScreen(point);
            double pinnedOffset = scroll.VerticalOffset;
            toggle();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            after = target.PointToScreen(point);
            if (row.IsExpanded || (after - before).Length > 1 || scroll.ScrollableHeight < pinnedOffset)
                throw new Exception($"Collapsing Vertices moved the clicked point from {before} to {after}.");
            scroll.ScrollToVerticalOffset(pinnedOffset - 20);
            window.UpdateLayout();
            if (Math.Abs(scroll.ScrollableHeight - (pinnedOffset - 20)) > 1)
                throw new Exception("The blank space below Vertices did not recede on upward scroll.");
            scroll.ScrollToTop();
            window.UpdateLayout();
            if (((FrameworkElement)scroll.Content).MinHeight != 0) throw new Exception("Scrolling back to the top retained a temporary height.");
        }
        CheckBottomToggle(label, () => Click(label, 1));
        CheckBottomToggle(arrow, () =>
        {
            if (Click(arrow, 1).Handled) throw new Exception("Plain arrow click should use the native toggle.");
            ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(arrow)).Toggle();
        });
        CheckBottomToggle(arrow, () => WithAlt(() => Click(arrow, 1)));
        fields.Height = 55;
        CheckBottomToggle(label, () => Click(label, 1), closeAtBottom: true);
        view.Items.Remove(row);
    }

    private static void CheckExplorerAltClick(SceneTree tree, Window window)
    {
        tree.Items.Clear();
        tree.ItemTemplate = new HierarchicalDataTemplate { ItemsSource = new Binding(nameof(Group.Children)) };
        tree.Items.Add(new Group(new Group(new Group(new Group())), new Group(new Group())));
        tree.Items.Add(new Group(new Group()));
        void Layout()
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        static SceneTreeItem Child(ItemsControl parent, int index = 0) =>
            (SceneTreeItem)parent.ItemContainerGenerator.ContainerFromIndex(index);
        Layout();
        var root = Child(tree);
        var sibling = Child(tree, 1);
        var arrow = TreeArrow(root);
        if (Click(arrow, 1).Handled || Child(root) != null) throw new Exception("Expected a native click and an unopened explorer branch.");
        WithAlt(() => { if (!Click(arrow, 1).Handled) throw new Exception("Explorer ignored Alt-click."); });
        Layout();
        var child = Child(root);
        var nested = Child(child);
        var otherChild = Child(root, 1);
        if (!root.IsExpanded || !child.IsExpanded || !nested.IsExpanded || !otherChild.IsExpanded || sibling.IsExpanded)
            throw new Exception("Recursive explorer expansion missed an unopened folder or expanded a sibling.");
        CheckArrowGeometry(TreeArrow(nested));
        WithAlt(() => Click(arrow, 1));
        Layout();
        if (root.IsExpanded || child.IsExpanded || nested.IsExpanded || otherChild.IsExpanded || sibling.IsExpanded)
            throw new Exception("Recursive explorer collapse left a folder expanded.");
        arrow.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Layout();
        if (!root.IsExpanded || Child(root).IsExpanded) throw new Exception("Ordinary reopen should leave folders collapsed.");
    }

    // Get/SetKeyboardState affects only the input queue of this isolated WPF test thread.
    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] state);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] state);

    private static void WithAlt(Action action)
    {
        var saved = new byte[256];
        if (!GetKeyboardState(saved)) throw new Exception("Could not read test-thread keyboard state.");
        try
        {
            var alt = new byte[256]; // Other physical modifiers must not affect the simulated Alt-only click.
            alt[KeyInterop.VirtualKeyFromKey(Key.LeftAlt)] = alt[0x12] = 0x80;
            if (!SetKeyboardState(alt) || Keyboard.Modifiers != ModifierKeys.Alt)
                throw new Exception("Could not set test-thread Alt modifier.");
            action();
        }
        finally { SetKeyboardState(saved); }
    }

    private static void CheckPropertyAltClick(PropertyView view, Window window)
    {
        var template = (ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             xmlns:s="clr-namespace:Stride.Core.Presentation.Controls;assembly=Stride.Core.Presentation.Wpf"
                             TargetType="s:PropertyViewItem">
              <StackPanel>
                <TextBlock x:Name="PropertyNameBlock" Text="Component"/>
                <ToggleButton x:Name="Arrow" IsChecked="{Binding IsExpanded, RelativeSource={RelativeSource AncestorType=s:PropertyViewItem}}"/>
                <CheckBox x:Name="Enabled"/>
                <ItemsPresenter x:Name="Children" Visibility="Collapsed"/>
              </StackPanel>
              <ControlTemplate.Triggers>
                <Trigger Property="IsExpanded" Value="True"><Setter TargetName="Children" Property="Visibility" Value="Visible"/></Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """);
        var style = new Style(typeof(PropertyViewItem));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        var root = new PropertyViewItem(view) { Template = template, ItemContainerStyle = style };
        view.Resources.Add(typeof(PropertyViewItem), style);
        root.ItemTemplate = new HierarchicalDataTemplate { ItemsSource = new Binding(nameof(Group.Children)) };
        root.Items.Add(new Group(new Group(new Group())));
        view.Items.Add(root);
        void Layout()
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        Layout();
        var arrow = (ToggleButton)template.FindName("Arrow", root);
        var label = (TextBlock)template.FindName("PropertyNameBlock", root);
        var enabled = (CheckBox)template.FindName("Enabled", root);
        var sibling = view.Properties.First();
        var siblingState = sibling.IsExpanded;
        if (root.ItemContainerGenerator.ContainerFromIndex(0) != null) throw new Exception("Expected a lazy property branch.");
        WithAlt(() =>
        {
            if (Click(enabled, 1).Handled || !Click(arrow, 1).Handled) throw new Exception("Incorrect Alt-click target.");
        });
        Layout();
        var child = (PropertyViewItem)root.ItemContainerGenerator.ContainerFromIndex(0);
        var nested = (PropertyViewItem)child.ItemContainerGenerator.ContainerFromIndex(0);
        if (!root.IsExpanded || !child.IsExpanded || !nested.IsExpanded || sibling.IsExpanded != siblingState)
            throw new Exception("Alt-click failed to expand the component's generated property branch.");
        WithAlt(() => { if (!Click(label, 1).Handled) throw new Exception("Component header ignored Alt-click."); });
        if (root.IsExpanded || child.IsExpanded || nested.IsExpanded) throw new Exception("Recursive property collapse missed a group.");
        Click(label, 1);
        Layout();
        if (!root.IsExpanded || child.IsExpanded || nested.IsExpanded || sibling.IsExpanded != siblingState)
            throw new Exception("Ordinary reopen changed nested groups or a sibling component.");
        view.Items.Remove(root);
        view.Resources.Remove(typeof(PropertyViewItem));
    }

    private static void CheckAltClick(SceneTreeItem row)
    {
        var nested = Folder(Folder());
        var branch = Folder(Folder(nested));
        var sibling = Folder(Folder());
        var parent = Folder(branch, sibling);
        row.DataContext = branch;
        row.SetBinding(SceneTreeItem.IsExpandedProperty, new Binding(nameof(branch.IsExpanded)) { Source = branch });
        var glyph = (UIElement)TreeArrow(row).Template.FindName("Up_Arrow", TreeArrow(row));
        WithAlt(() =>
        {
            foreach (bool expanded in new[] { true, false })
            {
                if (!Click(glyph, 1).Handled || branch.IsExpanded != expanded ||
                    branch.Children[0].IsExpanded != expanded || nested.IsExpanded != expanded ||
                    sibling.IsExpanded || parent.IsExpanded)
                    throw new Exception("Alt-click should toggle every descendant branch of the clicked arrow.");
            }
        });
        TreeArrow(row).SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        if (!row.IsExpanded || nested.IsExpanded || branch.Children[0].IsExpanded)
            throw new Exception("Ordinary reopen should leave the descendants collapsed.");
    }

    private static EntityFolderViewModel Folder(params EntityHierarchyItemViewModel[] children)
    {
        // Isolate native folder expansion and property notifications from the rest of an editor session.
        var folder = (EntityFolderViewModel)RuntimeHelpers.GetUninitializedObject(typeof(EntityFolderViewModel));
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(ViewModelBase).GetField("DependentProperties", fields)!.SetValue(folder, new Dictionary<string, string[]>());
        typeof(DispatcherViewModel).GetField("<Dispatcher>k__BackingField", fields)!.SetValue(folder,
            new Stride.Core.Presentation.View.DispatcherService(Application.Current.Dispatcher));
        var items = new ObservableList<EntityHierarchyItemViewModel>();
        foreach (var child in children) items.Add(child);
        typeof(EntityHierarchyItemViewModel).GetProperty(nameof(folder.Children))!.DeclaringType!
            .GetField("children", fields)!.SetValue(folder, items);
        return folder;
    }

    private static MouseButtonEventArgs Click(UIElement target, int count, MouseButton button = MouseButton.Left)
    {
        var args = Args(button, count); args.RoutedEvent = Mouse.PreviewMouseDownEvent;
        target.RaiseEvent(args); return args;
    }
    private static MouseButtonEventArgs Args(MouseButton button, int count)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button);
        typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.SetValue(args, count);
        return args;
    }
}
