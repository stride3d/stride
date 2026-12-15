using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Stride.Assets.Presentation.AssetEditors.EntityHierarchyEditor.ViewModels;
using Stride.Assets.Presentation.AssetEditors.SceneEditor.ViewModels;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.View;
using Stride.Core.Assets.Editor.View.Controls;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Quantum.ViewModels;
using Stride.Engine;
using CancelRoutedEventArgs = Stride.Core.Presentation.Core.CancelRoutedEventArgs;
using CancelRoutedEventHandler = Stride.Core.Presentation.Core.CancelRoutedEventHandler;
using PropertyView = Stride.Core.Presentation.Controls.PropertyView;
using PropertyViewItemEventArgs = Stride.Core.Presentation.Controls.PropertyViewItemEventArgs;
using PropertyViewItem = Stride.Core.Presentation.Controls.PropertyViewItem;
using SceneTree = Stride.Core.Presentation.Controls.TreeView;
using SceneTreeItem = Stride.Core.Presentation.Controls.TreeViewItem;
using SceneTreeItemEventArgs = Stride.Core.Presentation.Controls.TreeViewItemEventArgs;
using ExpandableItemsControl = Stride.Core.Presentation.Controls.ExpandableItemsControl;
using SearchComboBox = Stride.Core.Presentation.Controls.SearchComboBox;
using VirtualizingTilePanel = Stride.Core.Presentation.Controls.VirtualizingTilePanel;

namespace Stride.GameStudio.Preview;

/// <summary>Disclosure gestures and hierarchy selection shortcuts in GameStudio.</summary>
internal sealed class PropertyGridClicks : IDisposable
{
    private static readonly object HitSizeKey = new();
    private static readonly object GlyphStretchKey = new();
    private static readonly object TriangleKey = new();
    private static readonly object ExpandedRotationKey = new();
    private readonly ResourceDictionary arrowResources = new();
    private static readonly object HierarchyOwnerKey = new();
    private static readonly object LeavingSearchKey = new();
    private readonly Dictionary<SceneTree, Style?> hierarchyStyles = new();
    private readonly Dictionary<SceneTree, SolutionExplorerLayout> explorerLayouts = new();
    private readonly AssetCollectionViewModel? assetView;
    private readonly FolderNavigationHistory? folderHistory;
    private (SessionObjectViewModel Item, FolderNavigationHistory.Search Search)? clickedResult;
    private System.Windows.Threading.DispatcherOperation? pendingReveal;
    private readonly ProjectSourceFolders? projectFolders;
    private readonly Dictionary<AssetViewUserControl, ToggleButton> searchButtons = [];
    private readonly HashSet<AssetViewUserControl> suspendedSelectionFocus = [];
    private readonly Dictionary<AssetViewUserControl, MenuItem> locationItems = [];
    private readonly Dictionary<FrameworkElement, Binding> originalCountBindings = [];
    private readonly Dictionary<EditableContentListBox, Binding> originalTileBindings = [];
    private readonly Dictionary<EditableContentListBox, ItemsPanelTemplate> originalTilePanels = [];
    private sealed record BranchState(bool Expanded);
    private readonly ConditionalWeakTable<ItemsControl, ConditionalWeakTable<object, BranchState>> pendingBranches = new();
    private readonly Dictionary<ScrollViewer, CollapseAnchor> collapseAnchors = new();
    private readonly Dictionary<SceneTree, TreeCollapseAnchor> treeAnchors = new();
    internal readonly record struct HierarchyOffset(double Horizontal, double Vertical, bool HasBottomSpace);
    private sealed class HierarchyScroll
    {
        public SceneTree? Tree;
        public HierarchyOffset LastVisible;
    }
    private static readonly ConditionalWeakTable<SceneEditorViewModel, HierarchyScroll> SceneScroll = new();
    internal static SceneTree? HierarchyTree(SceneEditorViewModel editor) =>
        SceneScroll.TryGetValue(editor, out var scroll) ? scroll.Tree : null;
    private static readonly DependencyProperty SizeArrowsProperty = DependencyProperty.RegisterAttached(
        "SizeArrows", typeof(bool), typeof(PropertyGridClicks),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public Window Owner { get; }
    private readonly MouseButtonEventHandler handler;

    static PropertyGridClicks()
    {
        SizeArrowsProperty.OverrideMetadata(typeof(ToggleButton), new FrameworkPropertyMetadata(OnSizeArrowsChanged));
        EventManager.RegisterClassHandler(typeof(SceneTree), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            var tree = (SceneTree)sender;
            ForEditorWindow(Window.GetWindow(tree))?.AttachHierarchy(tree);
        }));
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnEditorEscape));
        EventManager.RegisterClassHandler(typeof(AssetViewUserControl), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            var pane = (AssetViewUserControl)sender;
            ForEditorWindow(Window.GetWindow(pane))?.AttachSearchButton(pane);
        }));
        EventManager.RegisterClassHandler(typeof(EditableContentListBox), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            var list = (EditableContentListBox)sender;
            ForEditorWindow(Window.GetWindow(list))?.AttachResultTiles(list);
        }));
        EventManager.RegisterClassHandler(typeof(VirtualizingTilePanel), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            var panel = (VirtualizingTilePanel)sender;
            ForEditorWindow(Window.GetWindow(panel))?.AttachTilePanel(panel);
        }));
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.KeyDownEvent, new KeyEventHandler(OnEditorEscape));
        EventManager.RegisterClassHandler(typeof(AssetViewUserControl), Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnAssetBackgroundClick));
        EventManager.RegisterClassHandler(typeof(PropertyView), ContextMenuService.ContextMenuOpeningEvent, new ContextMenuEventHandler(OnComponentMenu));
        EventManager.RegisterClassHandler(typeof(Window), Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnFolderButton), true);
    }

    private static void OnFolderButton(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        if (ForEditorWindow((Window)sender) is not { folderHistory: not null } clicks || InputManager.Current.IsInMenuMode) return;
        if (!clicks.IsBrowserPane(e.OriginalSource as DependencyObject) && !clicks.IsBrowserPane(Keyboard.FocusedElement as DependencyObject)) return;
        clicks.folderHistory.Navigate(e.ChangedButton);
        e.Handled = true;
    }

    private bool IsBrowserPane(DependencyObject? node)
    {
        for (; node != null; node = Parent(node))
        {
            if (node is AssetViewUserControl assets) return ReferenceEquals(assets.AssetCollection, assetView);
            if (node is SceneTree { Name: "DirectoryTreeView" }) return true;
            if (node is DockPanel panel && panel.Children.OfType<SceneTree>().Any(tree => tree.Name == "DirectoryTreeView")) return true;
        }
        return false;
    }

    private static PropertyGridClicks? ForEditorWindow(Window? window)
    {
        // Detached docking panes have their own key route. Dialogs have their own Escape behavior.
        if (window?.GetType().FullName is "AvalonDock.Controls.LayoutAnchorableFloatingWindowControl"
            or "AvalonDock.Controls.LayoutDocumentFloatingWindowControl")
            window = window.Owner ?? Application.Current.MainWindow;
        return window?.Resources[HierarchyOwnerKey] as PropertyGridClicks;
    }

    private static void OnEditorEscape(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.IsRepeat || Keyboard.Modifiers != ModifierKeys.None) return;
        if (ForEditorWindow((Window)sender) is not { } clicks || InputManager.Current.IsInMenuMode) return;
        for (var node = e.OriginalSource as DependencyObject; node != null; node = Parent(node))
        {
            if (node is TextBoxBase or Stride.Core.Presentation.Controls.TextBoxBase or PasswordBox or MenuBase or MenuItem
                or ComboBox { IsDropDownOpen: true } or SearchComboBox { IsDropDownOpen: true }
                or SceneTreeItem { IsEditing: true } or EditableContentListBoxItem { IsEditing: true }) return;
            if (node is AssetViewUserControl pane && pane.AssetCollection is { SelectedContent.Count: > 0 } browser &&
                ReferenceEquals(browser, clicks.assetView))
            {
                clicks.ClearAssetSelection(pane);
                e.Handled = true;
                return;
            }
        }
        // Stride tree rows consume Escape even outside rename mode. Other controls get first chance to cancel.
        if (e.RoutedEvent == Keyboard.PreviewKeyDownEvent && e.OriginalSource is not SceneTreeItem { IsEditing: false }) return;
        foreach (var tree in clicks.hierarchyStyles.Keys)
        {
            if (tree.Name != "HierarchyTreeView" || !tree.IsVisible ||
                tree.DataContext is not EntityHierarchyEditorViewModel editor || editor.SelectedContent.Count == 0) continue;
            editor.ClearSelection();
            e.Handled = true;
            return;
        }
    }

    private static void OnAssetBackgroundClick(object sender, MouseButtonEventArgs e)
    {
        var pane = (AssetViewUserControl)sender;
        if (e.ChangedButton != MouseButton.Left || pane.AssetCollection is not { } browser ||
            ForEditorWindow(Window.GetWindow(pane)) is not { } clicks || clicks.assetView != browser ||
            pane.FindName("AssetViewPresenter") is not ContentPresenter { Parent: Grid results }) return;
        for (var node = e.OriginalSource as DependencyObject; node != null && node != pane; node = Parent(node))
        {
            if (node is EditableContentListBoxItem { IsEditing: false } tile)
            {
                clicks.clickedResult = null;
                if (Keyboard.Modifiers != ModifierKeys.None) return;
                if (e.ClickCount == 1 && tile.DataContext is SessionObjectViewModel item && item is AssetViewModel or DirectoryViewModel &&
                    clicks.projectFolders?.CaptureSearch(item) is { } searchVisit)
                    clicks.clickedResult = (item, searchVisit);
                if (e.ClickCount == 2 && tile.DataContext is DirectoryBaseViewModel folder)
                    e.Handled = clicks.EnterFilteredFolder(folder, pane);
                return;
            }
            if (node is ListBoxItem or ScrollBar or Thumb or ButtonBase or TextBoxBase) return;
            if (node != results) continue;
            clicks.clickedResult = null;
            if (pane.FindName("FilterSearchComboBox") is SearchComboBox search && (search.IsDropDownOpen || search.IsKeyboardFocusWithin))
            {
                pane.Focus();
                search.SetCurrentValue(SearchComboBox.IsDropDownOpenProperty, false);
            }
            if (browser.SelectedContent.Count > 0) clicks.ClearAssetSelection(pane);
            return;
        }
    }

    private void ClearAssetSelection(AssetViewUserControl pane)
    {
        clickedResult = null;
        pane.Focus();
        pane.AssetCollection.ClearSelection();
    }

    internal PropertyGridClicks(Window owner, AssetCollectionViewModel? assetView = null)
    {
        Owner = owner;
        this.assetView = assetView;
        const double hitSize = 16;
        const double glyphSize = 10;
        const double center = hitSize / 2;
        // Place the triangle's centroid at the native template's rotation origin, the center of the button.
        const double baseX = center - glyphSize / 3;
        var triangle = new StreamGeometry();
        using (var outline = triangle.Open())
        {
            outline.BeginFigure(new Point(baseX, center - glyphSize / 2), true, true);
            outline.LineTo(new Point(baseX + glyphSize, center), true, false);
            outline.LineTo(new Point(baseX, center + glyphSize / 2), true, false);
        }
        triangle.Freeze();
        arrowResources.Add(HitSizeKey, hitSize);
        arrowResources.Add(GlyphStretchKey, Stretch.None);
        arrowResources.Add(TriangleKey, triangle);
        var rotation = new RotateTransform(90);
        rotation.Freeze();
        arrowResources.Add(ExpandedRotationKey, rotation);
        owner.Resources.MergedDictionaries.Add(arrowResources);
        owner.Resources.Add(HierarchyOwnerKey, this);
        foreach (var tree in StatusBarChrome.Descendants(owner).OfType<SceneTree>().ToArray())
            AttachHierarchy(tree);
        if (assetView?.Session is { } session)
        {
            projectFolders = new ProjectSourceFolders(session, owner.Dispatcher);
            foreach (var pane in StatusBarChrome.Descendants(owner).OfType<AssetViewUserControl>().ToArray())
                AttachSearchButton(pane);
        }
        if (assetView != null)
        {
            folderHistory = new(assetView.SelectedLocations, owner.Dispatcher, projectFolders, RestoreSearch);
            assetView.PropertyChanged += SearchPropertyChanged;
            assetView.FilteredContent.CollectionChanged += SearchRowsChanged;
            assetView.SelectedLocations.CollectionChanged += SearchLocationChanged;
        }
        owner.SetValue(SizeArrowsProperty, true);
        handler = OnPreviewMouseDown;
        owner.AddHandler(Mouse.PreviewMouseDownEvent, handler);
        owner.AddHandler(PropertyView.PrepareItemEvent, new EventHandler<PropertyViewItemEventArgs>(OnPrepareProperty));
    }

    private void SearchLocationChanged(object? sender, NotifyCollectionChangedEventArgs e) => clickedResult = null;

    private void SearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AssetCollectionViewModel.AssetFilterPattern)) QueueSearchReveal();
    }

    private void SearchRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueSearchReveal();

    private void QueueSearchReveal()
    {
        if (clickedResult == null || pendingReveal != null) return;
        // Native filter changes rebuild the collection and can drop its tile selection.
        // Let that rebuild (and any focus-loss restoration of the query) finish first.
        pendingReveal = Owner.Dispatcher.InvokeAsync(() =>
        {
            pendingReveal = null;
            if (clickedResult is not { } result) return;
            if (HasSearch())
            {
                if (!projectFolders!.Tiles.Items.Contains(result.Item)) clickedResult = null;
                return;
            }
            clickedResult = null;
            RevealResult(result.Item, result.Search);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private bool HasSearch() => !string.IsNullOrEmpty(assetView!.AssetFilterPattern) ||
        assetView.CurrentAssetFilters.Any(filter => filter.IsActive);

    private void AttachResultTiles(EditableContentListBox list)
    {
        if (projectFolders == null || !ReferenceEquals(list.ItemsSource, assetView!.FilteredContent) ||
            BindingOperations.GetBinding(list, ItemsControl.ItemsSourceProperty) is not { Path.Path: "FilteredContent" } binding ||
            !originalTileBindings.TryAdd(list, binding)) return;
        list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding { Source = projectFolders.Tiles.Items });
        list.Unloaded += OnResultListUnloaded;
        if (StatusBarChrome.Descendants(list).OfType<VirtualizingTilePanel>().FirstOrDefault() is { } panel) AttachTilePanel(panel);
    }

    private void AttachTilePanel(VirtualizingTilePanel panel)
    {
        if (panel.GetType() != typeof(VirtualizingTilePanel) || ItemsControl.GetItemsOwner(panel) is not EditableContentListBox list ||
            !originalTileBindings.ContainsKey(list)) return;
        // Finish the native panel's Loaded handlers before detaching it (including keyboard navigation).
        list.Dispatcher.InvokeAsync(() =>
        {
            if (!panel.IsLoaded || ItemsControl.GetItemsOwner(panel) != list || !originalTileBindings.ContainsKey(list) ||
                !originalTilePanels.TryAdd(list, list.ItemsPanel)) return;
            RecyclingAssetTilePanel.SwapTemplate(list, RecyclingAssetTilePanel.CreateTemplate(panel, projectFolders!.Tiles));
        });
    }

    private void OnResultListUnloaded(object sender, RoutedEventArgs e) => DetachResultTiles((EditableContentListBox)sender);

    private void DetachResultTiles(EditableContentListBox list)
    {
        list.Unloaded -= OnResultListUnloaded;
        if (originalTilePanels.Remove(list, out var template)) RecyclingAssetTilePanel.SwapTemplate(list, template);
        if (originalTileBindings.Remove(list, out var binding)) list.SetBinding(ItemsControl.ItemsSourceProperty, binding);
    }

    private void AttachSearchButton(AssetViewUserControl pane)
    {
        if (projectFolders == null || pane.AssetCollection != assetView || searchButtons.ContainsKey(pane)) return;
        var search = (SearchComboBox)pane.FindName("FilterSearchComboBox");
        foreach (var list in StatusBarChrome.Descendants(pane).OfType<EditableContentListBox>().ToArray())
            AttachResultTiles(list);
        search.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(OnSearchTextChanged), true);
        search.AddHandler(Stride.Core.Presentation.Controls.TextBoxBase.ValidatingEvent, new CancelRoutedEventHandler(OnSearchValidating));
        search.PreviewLostKeyboardFocus += LeavingSearch;
        search.IsKeyboardFocusWithinChanged += SearchFocusChanged;
        UpdateSelectionFocus(pane, search.IsKeyboardFocusWithin);
        pane.ContextMenuOpening += OpenAssetMenu;
        var toolbar = (ToolBar)search.Parent;
        toolbar.PreviewGotKeyboardFocus += EnteringSearchToolbar;
        // The list binds to the WPF collection view. Its empty-state message and
        // presenter normally count the underlying (unfiltered) list instead.
        if (pane.FindName("AssetViewPresenter") is ContentPresenter { Parent: Grid grid })
        {
            foreach (FrameworkElement element in grid.Children.OfType<FrameworkElement>())
            {
                if (BindingOperations.GetBinding(element, UIElement.VisibilityProperty) is not { Path.Path: "FilteredContent.Count" } binding) continue;
                originalCountBindings.Add(element, binding);
                element.SetBinding(UIElement.VisibilityProperty, new Binding("Count")
                {
                    Source = projectFolders.Tiles.Items,
                    Converter = binding.Converter,
                    ConverterParameter = binding.ConverterParameter
                });
            }
        }
        var button = new ToggleButton
        {
            Content = "Project",
            IsChecked = projectFolders.SearchProject,
            ToolTip = "Search all project assets and scripts with the active filters. Turn off to use the current Asset View folder setting."
        };
        System.Windows.Automation.AutomationProperties.SetName(button, "Search entire project");
        ToolBar.SetOverflowMode(button, OverflowMode.Never);
        toolbar.Items.Insert(toolbar.Items.IndexOf(search), button);
        button.Click += OnSearchScopeChanged;
        searchButtons.Add(pane, button);
        pane.Unloaded += OnSearchPaneUnloaded;
    }

    private void OnSearchScopeChanged(object sender, RoutedEventArgs e)
    {
        bool enabled = ((ToggleButton)sender).IsChecked == true;
        projectFolders!.SearchProject = enabled;
        foreach (var button in searchButtons.Values) button.IsChecked = enabled;
    }

    private void SearchFocusChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        for (var node = (DependencyObject)sender; node != null; node = Parent(node))
        {
            if (node is not AssetViewUserControl pane) continue;
            UpdateSelectionFocus(pane, (bool)e.NewValue);
            return;
        }
    }

    private void UpdateSelectionFocus(AssetViewUserControl pane, bool searching)
    {
        // Repopulating the results reselects existing assets. Stride normally focuses
        // the list on that notification, which takes the next keystroke from the filter.
        if (searching && pane.GiveFocusOnSelectionChange && suspendedSelectionFocus.Add(pane))
            pane.SetCurrentValue(AssetViewUserControl.GiveFocusOnSelectionChangeProperty, false);
        else if (!searching && suspendedSelectionFocus.Remove(pane))
            pane.SetCurrentValue(AssetViewUserControl.GiveFocusOnSelectionChangeProperty, true);
    }

    private static void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (e.OriginalSource is not TextBox { Name: "PART_EditableTextBox" } input || sender is not SearchComboBox search) return;
        // SearchComboBox.Clear empties the input on both logical and keyboard focus loss.
        // Keep the displayed result list stable throughout the click that transfers focus.
        if (input.Text.Length == 0 && search.Resources.Contains(LeavingSearchKey)) return;
        if (search.SearchText != input.Text)
            search.SetCurrentValue(SearchComboBox.SearchTextProperty, input.Text);
    }

    private static void OnSearchValidating(object sender, CancelRoutedEventArgs e)
    {
        // Stride restores only CaretIndex when validation opens the suggestions.
        // Open them before that handler runs so WPF retains the selection and its direction.
        if (!e.Cancel && sender is SearchComboBox { IsDropDownOpen: false } search &&
            e.OriginalSource is TextBox { IsKeyboardFocused: true, SelectionLength: > 0 } input &&
            ReferenceEquals(input.TemplatedParent, search) && !search.Resources.Contains(LeavingSearchKey))
            search.SetCurrentValue(SearchComboBox.IsDropDownOpenProperty, true);
    }

    private static void LeavingSearch(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.OldFocus is TextBox { Name: "PART_EditableTextBox" } input)
            PreserveSearch((SearchComboBox)sender, input);
    }

    private static void EnteringSearchToolbar(object sender, KeyboardFocusChangedEventArgs e)
    {
        // A toolbar remembers logical focus after a click in the results. Returning to a
        // different toolbar control then makes Stride clear the search a second time.
        if (FocusManager.GetFocusedElement((ToolBar)sender) is TextBox
            { TemplatedParent: SearchComboBox { Name: "FilterSearchComboBox" } search } input && e.NewFocus != input)
            PreserveSearch(search, input);
    }

    private static void PreserveSearch(SearchComboBox search, TextBox input)
    {
        if (input.Text.Length == 0 || search.Resources.Contains(LeavingSearchKey)) return;
        var query = input.Text;
        search.Resources[LeavingSearchKey] = query;
        search.Dispatcher.InvokeAsync(() =>
        {
            if (!Equals(search.Resources[LeavingSearchKey], query)) return;
            search.Resources.Remove(LeavingSearchKey);
            // Finish the native Clear before restoring Text. A nested write in TextChanged
            // lets the outer change reset Stride's HasText flag and display the watermark.
            if (input.Text.Length == 0) input.SetCurrentValue(TextBox.TextProperty, query);
        }, System.Windows.Threading.DispatcherPriority.Send);
    }

    private bool EnterFilteredFolder(DirectoryBaseViewModel folder, UIElement focus)
    {
        if (projectFolders?.CaptureSearch(folder) is not { } search) return false;
        folderHistory!.RememberSearch(search);
        focus.Focus();
        SetSearchText("");
        EnterFolder(folder);
        folderHistory.RecordDestination();
        return true;
    }

    private void EnterFolder(DirectoryBaseViewModel folder)
    {
        projectFolders!.EnterFolder(projectFolders.VisibleFolder(folder));
        foreach (var explorer in explorerLayouts.Values) explorer.QueueReveal();
    }

    private void RestoreSearch(FolderNavigationHistory.Search? search)
    {
        SetSearchText(search?.Query ?? "");
        var selected = projectFolders!.RestoreSearch(search);
        foreach (var button in searchButtons.Values) button.IsChecked = projectFolders.SearchProject;
        if (selected != null) ScrollToResult(selected);
    }

    private void SetSearchText(string query)
    {
        clickedResult = null;
        foreach (var pane in searchButtons.Keys)
        {
            var search = (SearchComboBox)pane.FindName("FilterSearchComboBox");
            search.Resources.Remove(LeavingSearchKey);
            if (search.Template?.FindName("PART_EditableTextBox", search) is TextBox input)
                input.SetCurrentValue(TextBox.TextProperty, query);
            search.SetCurrentValue(SearchComboBox.SearchTextProperty, query);
            search.SetCurrentValue(SearchComboBox.IsDropDownOpenProperty, false);
        }
    }

    private void OpenAssetMenu(object sender, ContextMenuEventArgs e)
    {
        var pane = (AssetViewUserControl)sender;
        if (pane.AssetContextMenu is not ContextMenu menu || pane.FindName("AssetViewPresenter") is not ContentPresenter { Parent: Grid results }) return;
        if (!locationItems.TryGetValue(pane, out var item))
        {
            item = new MenuItem { Header = "Go to file location" };
            locationItems.Add(pane, item);
            item.Click += (_, _) =>
            {
                if (item.Tag is AssetViewModel target) RevealResult(target, projectFolders!.CaptureSearch(target));
            };
        }
        if (item.Parent != menu)
        {
            (item.Parent as ContextMenu)?.Items.Remove(item);
            menu.Items.Add(item);
        }
        object? content = pane.AssetCollection.SingleSelectedAsset;
        item.Tag = null;
        item.Visibility = Visibility.Collapsed;
        for (var node = e.OriginalSource as DependencyObject; node != null; node = Parent(node))
        {
            if (node is ListBoxItem row) content = row.DataContext;
            if (node != results) continue;
            if (content is AssetViewModel target)
            {
                item.Tag = target;
                item.Visibility = Visibility.Visible;
            }
            return;
        }
    }

    private void RevealResult(SessionObjectViewModel item, FolderNavigationHistory.Search? search = null)
    {
        var folder = item switch
        {
            AssetViewModel { IsDeleted: false, Directory: { } source } => projectFolders!.VisibleFolder(source),
            DirectoryViewModel directory => directory.Parent,
            _ => null
        };
        if (folder == null || !FolderNavigationHistory.IsAvailableFolder(folder)) return;
        if (search != null) folderHistory!.RememberSearch(search);
        SetSearchText("");
        projectFolders!.RevealResult(folder, item);
        if (search != null) folderHistory!.RecordDestination();
        foreach (var explorer in explorerLayouts.Values) explorer.QueueReveal();
        ScrollToResult(item);
    }

    private void ScrollToResult(object result)
    {
        // Selection can arrive while the dock tab is hidden or its tile panel is being
        // replaced. Scroll after the new panel has measured the destination folder.
        Owner.Dispatcher.InvokeAsync(() =>
        {
            if (assetView?.SelectedContent.Contains(result) != true) return;
            foreach (var list in originalTileBindings.Keys.Where(list => list.IsVisible && list.SelectedItem == result))
                list.ScrollIntoView(result);
        }, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void OnSearchPaneUnloaded(object sender, RoutedEventArgs e) => DetachSearchButton((AssetViewUserControl)sender);

    private void DetachSearchButton(AssetViewUserControl pane)
    {
        pane.Unloaded -= OnSearchPaneUnloaded;
        pane.ContextMenuOpening -= OpenAssetMenu;
        if (locationItems.Remove(pane, out var item) && item.Parent is ContextMenu menu) menu.Items.Remove(item);
        var search = (SearchComboBox)pane.FindName("FilterSearchComboBox");
        search.PreviewLostKeyboardFocus -= LeavingSearch;
        search.IsKeyboardFocusWithinChanged -= SearchFocusChanged;
        UpdateSelectionFocus(pane, false);
        search.RemoveHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(OnSearchTextChanged));
        search.RemoveHandler(Stride.Core.Presentation.Controls.TextBoxBase.ValidatingEvent, new CancelRoutedEventHandler(OnSearchValidating));
        if (pane.FindName("AssetViewPresenter") is ContentPresenter { Parent: Grid grid })
            foreach (var element in grid.Children.OfType<FrameworkElement>())
                if (originalCountBindings.Remove(element, out var binding)) element.SetBinding(UIElement.VisibilityProperty, binding);
        var button = searchButtons[pane];
        button.Click -= OnSearchScopeChanged;
        var toolbar = (ToolBar)button.Parent;
        toolbar.PreviewGotKeyboardFocus -= EnteringSearchToolbar;
        toolbar.Items.Remove(button);
        searchButtons.Remove(pane);
    }

    private void AttachHierarchy(SceneTree tree)
    {
        if (tree.Name is not ("HierarchyTreeView" or "DirectoryTreeView") || !hierarchyStyles.TryAdd(tree, tree.ItemContainerStyle)) return;
        tree.Unloaded += OnHierarchyUnloaded;
        tree.PreviewMouseDown += OnHierarchyMouseDown;
        if (tree.Name == "HierarchyTreeView")
        {
            // Stride sets the hierarchy's DataContext after the preview finishes initializing.
            tree.DataContextChanged += OnHierarchyContextChanged;
            if (tree.DataContext is SceneEditorViewModel editor) SceneScroll.GetOrCreateValue(editor).Tree = tree;
            tree.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnHierarchyScrollChanged));
        }
        if (tree.Name == "DirectoryTreeView")
        {
            tree.PrepareItem += OnPrepareExplorerRow;
            if (SolutionExplorerLayout.Attach(tree) is { } layout) explorerLayouts.Add(tree, layout);
        }
        // Stride supplies the container style to newly generated rows at every depth.
        var style = new Style(typeof(SceneTreeItem), tree.ItemContainerStyle);
        if (Owner.TryFindResource(EditorAccent.TreeTemplateKey) is ControlTemplate)
            style.Setters.Add(new Setter(Control.TemplateProperty, new DynamicResourceExtension(EditorAccent.TreeTemplateKey)));
        style.Setters.Add(new EventSetter(FrameworkElement.LoadedEvent, new RoutedEventHandler(OnHierarchyRowLoaded)));
        tree.Resources.MergedDictionaries.Add(arrowResources);
        tree.SetCurrentValue(ItemsControl.ItemContainerStyleProperty, style);
        foreach (var row in StatusBarChrome.Descendants(tree).OfType<SceneTreeItem>())
        {
            SizeHierarchyRow(row);
        }
    }

    private static void OnHierarchyRowLoaded(object sender, RoutedEventArgs e) => SizeHierarchyRow((SceneTreeItem)sender);

    private static void SizeHierarchyRow(SceneTreeItem row)
    {
        if (row.Template?.FindName("Expander", row) is ToggleButton button)
            ApplyArrowSize(button);
    }

    private void OnHierarchyMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ChangedButton != MouseButton.Left) return;
        var tree = (SceneTree)sender;
        for (var node = e.OriginalSource as DependencyObject; node != null && node != sender; node = Parent(node))
        {
            if (node is SceneTreeItem header)
            {
                if (e.ClickCount == 2 && header.IsEnabled && !header.IsEditing && header.HasItems)
                    AnchorTreeHeader(tree, header);
                return;
            }
            if (node is TextBoxBase or Stride.Core.Presentation.Controls.TextBoxBase or Selector or Thumb) return;
            if (node is not ButtonBase button) continue;
            if (button is ToggleButton { Name: "Expander", IsEnabled: true, TemplatedParent: SceneTreeItem row })
            {
                if (!row.HasItems) return;
                AnchorTreeHeader(tree, row);
                if (Keyboard.Modifiers != ModifierKeys.Alt) return;
                if (tree.Name == "DirectoryTreeView")
                {
                    SetRowBranch(row, new BranchState(!row.IsExpanded), pendingBranches.GetOrCreateValue(tree));
                    e.Handled = true;
                }
                else if (row.DataContext is EntityHierarchyItemViewModel item)
                {
                    SetBranchExpanded(item, !row.IsExpanded);
                    e.Handled = true;
                }
            }
            return;
        }
    }

    private void AnchorTreeHeader(SceneTree tree, SceneTreeItem row)
    {
        if (tree.Template?.FindName("PART_Scroller", tree) is not ScrollViewer scroll) return;
        PinBottomOffset(scroll);
        if (!row.IsExpanded || scroll.VerticalOffset <= 0 ||
            row.Template?.FindName("itemsPresenter", row) is not ItemsPresenter children) return;

        // The native tree panel measures its extent from the root row sizes. A margin
        // after the final visible root preserves the position of subsequent siblings too.
        double missing = scroll.VerticalOffset + scroll.ViewportHeight - (scroll.ExtentHeight - children.ActualHeight);
        ReserveTreeSpace(tree, scroll, missing);
    }

    private void ReserveTreeSpace(SceneTree tree, ScrollViewer scroll, double missing)
    {
        if (missing <= 0) return;
        if (treeAnchors.TryGetValue(tree, out var anchor))
        {
            anchor.Reserve(missing);
            return;
        }
        for (int i = tree.Items.Count - 1; i >= 0; i--)
        {
            if (tree.ItemContainerGenerator.ContainerFromIndex(i) is not SceneTreeItem { IsVisible: true } last) continue;
            anchor = new TreeCollapseAnchor(this, tree, scroll, last);
            treeAnchors.Add(tree, anchor);
            anchor.Reserve(missing);
            return;
        }
    }

    private void OnHierarchyScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is SceneTree { IsVisible: true, DataContext: SceneEditorViewModel editor } tree &&
            e.OriginalSource is ScrollViewer { ViewportHeight: > 0 } scroll && scroll.TemplatedParent == tree)
            SceneScroll.GetOrCreateValue(editor).LastVisible = new(scroll.HorizontalOffset, scroll.VerticalOffset, treeAnchors.ContainsKey(tree));
    }

    private static void OnHierarchyContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is SceneEditorViewModel editor) SceneScroll.GetOrCreateValue(editor).Tree = (SceneTree)sender;
    }

    internal static HierarchyOffset CaptureHierarchyOffset(SceneEditorViewModel editor)
    {
        if (!SceneScroll.TryGetValue(editor, out var state)) return default;
        if (state.Tree is { IsVisible: true } tree &&
            tree.Template?.FindName(SceneTree.ScrollViewerPartName, tree) is ScrollViewer scroll)
            return new(scroll.HorizontalOffset, scroll.VerticalOffset, ForEditorWindow(Window.GetWindow(tree))?.treeAnchors.ContainsKey(tree) == true);
        return state.LastVisible;
    }

    internal static void RestoreHierarchyOffset(SceneEditorViewModel editor, HierarchyOffset offset)
    {
        if (!SceneScroll.TryGetValue(editor, out var state) || state.Tree is not { IsLoaded: true } tree ||
            tree.Template?.FindName(SceneTree.ScrollViewerPartName, tree) is not ScrollViewer scroll) return;
        tree.UpdateLayout();
        if (offset.HasBottomSpace)
            ForEditorWindow(Window.GetWindow(tree))?.ReserveTreeSpace(tree, scroll, offset.Vertical + scroll.ViewportHeight - scroll.ExtentHeight);
        scroll.ScrollToHorizontalOffset(offset.Horizontal);
        scroll.ScrollToVerticalOffset(offset.Vertical);
        tree.UpdateLayout();
    }

    private sealed class TreeCollapseAnchor
    {
        private readonly PropertyGridClicks owner;
        private readonly SceneTree tree;
        private readonly ScrollViewer scroll;
        private readonly SceneTreeItem last;
        private readonly Thickness originalMargin;
        private double extra;

        public TreeCollapseAnchor(PropertyGridClicks owner, SceneTree tree, ScrollViewer scroll, SceneTreeItem last)
        {
            this.owner = owner;
            this.tree = tree;
            this.scroll = scroll;
            this.last = last;
            originalMargin = last.Margin;
            scroll.ScrollChanged += OnScrollChanged;
            ((INotifyCollectionChanged)tree.Items).CollectionChanged += OnRootsChanged;
            last.Unloaded += OnUnloaded;
        }

        public void Reserve(double missing) => SetExtra(extra + missing);

        private void SetExtra(double height)
        {
            extra = height;
            var margin = originalMargin;
            margin.Bottom += extra;
            last.SetCurrentValue(FrameworkElement.MarginProperty, margin);
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.OriginalSource != scroll) return;
            double spare = scroll.ScrollableHeight - scroll.VerticalOffset;
            if (spare >= extra || scroll.VerticalOffset == 0) Release();
            else if (spare > 0) SetExtra(extra - spare);
        }

        private void OnRootsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Release();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Release();

        public void Release()
        {
            last.Unloaded -= OnUnloaded;
            ((INotifyCollectionChanged)tree.Items).CollectionChanged -= OnRootsChanged;
            scroll.ScrollChanged -= OnScrollChanged;
            SetExtra(0);
            owner.treeAnchors.Remove(tree);
        }
    }

    private static void SetBranchExpanded(EntityHierarchyItemViewModel item, bool expanded)
    {
        if (!item.Children.Any()) return;
        foreach (var child in item.Children) SetBranchExpanded(child, expanded);
        item.IsExpanded = expanded;
    }

    private void OnHierarchyUnloaded(object sender, RoutedEventArgs e) => DetachHierarchy((SceneTree)sender);

    private void DetachHierarchy(SceneTree tree)
    {
        if (tree.Name == "HierarchyTreeView")
        {
            tree.DataContextChanged -= OnHierarchyContextChanged;
            tree.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnHierarchyScrollChanged));
        }
        tree.Unloaded -= OnHierarchyUnloaded;
        tree.PreviewMouseDown -= OnHierarchyMouseDown;
        if (treeAnchors.TryGetValue(tree, out var anchor)) anchor.Release();
        if (tree.Name == "DirectoryTreeView")
        {
            tree.PrepareItem -= OnPrepareExplorerRow;
            if (explorerLayouts.Remove(tree, out var layout)) layout.Dispose();
            pendingBranches.Remove(tree);
        }
        tree.Resources.MergedDictionaries.Remove(arrowResources);
        tree.SetCurrentValue(ItemsControl.ItemContainerStyleProperty, hierarchyStyles[tree]);
        hierarchyStyles.Remove(tree);
    }

    private static void OnSizeArrowsChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var button = (ToggleButton)sender;
        if ((bool)e.NewValue)
        {
            // An instance handler opts newly generated buttons into WPF's Loaded broadcast.
            button.Loaded += OnArrowLoaded;
            if (button.IsLoaded) SizeDisclosureArrow(button);
        }
        else
        {
            button.Loaded -= OnArrowLoaded;
        }
    }

    private static void OnArrowLoaded(object sender, RoutedEventArgs e) => SizeDisclosureArrow((ToggleButton)sender);

    private static void SizeDisclosureArrow(ToggleButton button)
    {
        if (IsPropertyArrow(button) && button.TryFindResource(HitSizeKey) != null) ApplyArrowSize(button);
    }

    private static bool IsPropertyArrow(ToggleButton button)
    {
        var binding = BindingOperations.GetBinding(button, ToggleButton.IsCheckedProperty);
        return binding?.Path?.Path == nameof(ExpandableItemsControl.IsExpanded) &&
            binding.RelativeSource?.AncestorType == typeof(PropertyViewItem);
    }

    private static void ApplyArrowSize(ToggleButton button)
    {
        button.SetResourceReference(FrameworkElement.MinWidthProperty, HitSizeKey);
        button.SetResourceReference(FrameworkElement.MinHeightProperty, HitSizeKey);
        button.ApplyTemplate();
        // Keep Stride's state visibility and theme brushes on the two paths.
        if (button.Template?.FindName("Up_Arrow", button) is System.Windows.Shapes.Path right &&
            button.Template.FindName("Down_Arrow", button) is System.Windows.Shapes.Path down)
        {
            SizeGlyph(right);
            SizeGlyph(down);
            down.SetResourceReference(UIElement.RenderTransformProperty, ExpandedRotationKey);
        }
    }

    private static void SizeGlyph(System.Windows.Shapes.Path glyph)
    {
        glyph.SetResourceReference(FrameworkElement.WidthProperty, HitSizeKey);
        glyph.SetResourceReference(FrameworkElement.HeightProperty, HitSizeKey);
        glyph.SetResourceReference(System.Windows.Shapes.Shape.StretchProperty, GlyphStretchKey);
        glyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty, TriangleKey);
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ChangedButton != MouseButton.Left) return;
        bool recursive = Keyboard.Modifiers == ModifierKeys.Alt;
        var item = FindHeaderItem(e.OriginalSource as DependencyObject, out bool arrow);
        if (item == null || !item.IsEnabled) return;
        if (!item.HasItems) return;
        AnchorHeader(item);
        if (arrow && !recursive) return; // The native arrow handles the click on release.
        e.Handled = true;
        if (recursive)
        {
            SetRowBranch(item, new BranchState(!item.IsExpanded), pendingBranches.GetOrCreateValue(item.PropertyView));
            return;
        }

        // Preserve native bindings and expansion notifications. Handle the event
        // before Stride's bubbling double-click handler can toggle it again.
        item.SetCurrentValue(ExpandableItemsControl.IsExpandedProperty, !item.IsExpanded);
        // Move focus so the previous field commits, without scrolling the whole expanded row into view.
        item.RequestBringIntoView += KeepHeaderInPlace;
        try { item.Focus(); }
        finally { item.RequestBringIntoView -= KeepHeaderInPlace; }
    }

    private static void KeepHeaderInPlace(object sender, RequestBringIntoViewEventArgs e)
    {
        if (ReferenceEquals(e.TargetObject, sender)) e.Handled = true;
    }

    private void AnchorHeader(PropertyViewItem row)
    {
        for (var parent = Parent(row); parent != null; parent = Parent(parent))
        {
            if (parent is not ScrollViewer scroll || scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) continue;
            if (row.IsExpanded && scroll.VerticalOffset > 0 && !scroll.CanContentScroll && scroll.Content is FrameworkElement content)
            {
                if (!collapseAnchors.TryGetValue(scroll, out var anchor))
                {
                    anchor = new CollapseAnchor(this, scroll, content, row.PropertyView);
                    collapseAnchors.Add(scroll, anchor);
                }
                anchor.ReserveViewport();
            }
            // ScrollToBottom retains an unbounded requested offset. Use its current, clamped
            // value so a larger extent adds space below the clicked header.
            PinBottomOffset(scroll);
            return;
        }
    }

    private static void PinBottomOffset(ScrollViewer scroll)
    {
        if (scroll.VerticalOffset == scroll.ScrollableHeight)
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset);
    }

    // Keep the existing viewport reachable when collapsing a row removes its scrollable extent.
    private sealed class CollapseAnchor
    {
        private readonly PropertyGridClicks owner;
        private readonly ScrollViewer scroll;
        private readonly FrameworkElement content;
        private readonly INotifyCollectionChanged roots;
        private readonly double originalMinHeight;

        public CollapseAnchor(PropertyGridClicks owner, ScrollViewer scroll, FrameworkElement content, PropertyView view)
        {
            this.owner = owner;
            this.scroll = scroll;
            this.content = content;
            originalMinHeight = content.MinHeight;
            roots = view.Items;
            roots.CollectionChanged += OnRootsChanged;
            scroll.ScrollChanged += OnScrollChanged;
            content.Unloaded += OnUnloaded;
        }

        public void ReserveViewport() => content.SetCurrentValue(FrameworkElement.MinHeightProperty,
            Math.Max(originalMinHeight, scroll.VerticalOffset + scroll.ViewportHeight));

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.OriginalSource != scroll || e.VerticalChange >= 0) return;
            if (scroll.VerticalOffset == 0) Release();
            else if (scroll.VerticalOffset + scroll.ViewportHeight < content.MinHeight) ReserveViewport();
        }

        private void OnRootsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Release();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Release();

        public void Release()
        {
            scroll.ScrollChanged -= OnScrollChanged;
            content.Unloaded -= OnUnloaded;
            roots.CollectionChanged -= OnRootsChanged;
            content.SetCurrentValue(FrameworkElement.MinHeightProperty, originalMinHeight);
            owner.collapseAnchors.Remove(scroll);
        }
    }

    private static void SetRowBranch(ExpandableItemsControl row, BranchState state, ConditionalWeakTable<object, BranchState> pending)
    {
        if (!row.HasItems) return;
        // Record any unrealized children before changing visibility can generate or release their containers.
        for (int i = 0; i < row.Items.Count; i++)
        {
            var child = row.Items[i];
            if (child == null) continue;
            if (row.ItemContainerGenerator.ContainerFromIndex(i) is ExpandableItemsControl container)
            {
                pending.Remove(child);
                SetRowBranch(container, state, pending);
            }
            else
                pending.AddOrUpdate(child, state);
        }
        row.SetCurrentValue(ExpandableItemsControl.IsExpandedProperty, state.Expanded);
    }

    private void OnPrepareProperty(object? sender, PropertyViewItemEventArgs e) =>
        ApplyPendingBranch(e.Container.PropertyView, e.Container, e.Item);

    private void OnPrepareExplorerRow(object? sender, SceneTreeItemEventArgs e) =>
        ApplyPendingBranch((SceneTree)sender!, e.Container, e.Item);

    private void ApplyPendingBranch(ItemsControl tree, ExpandableItemsControl row, object item)
    {
        if (item == null || !pendingBranches.TryGetValue(tree, out var pending) ||
            !pending.TryGetValue(item, out _)) return;
        // Stride queues its default expansion during PrepareItem. Apply the user's choice after that.
        row.Dispatcher.InvokeAsync(() =>
        {
            if (!pendingBranches.TryGetValue(tree, out var current) || !current.TryGetValue(item, out var state) ||
                ItemsControl.ItemsControlFromItemContainer(row)?.ItemContainerGenerator.ItemFromContainer(row) != item) return;
            current.Remove(item);
            SetRowBranch(row, state, current);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static PropertyViewItem? FindHeaderItem(DependencyObject? source, out bool arrow)
    {
        arrow = false;
        bool header = false;
        for (var node = source; node != null; node = Parent(node))
        {
            // Stop at the closest property: a child click must never toggle its parent.
            if (node is PropertyViewItem item) return header ? item : null;
            if (node is ToggleButton button && button.IsEnabled && IsPropertyArrow(button))
            {
                arrow = true;
                header = true;
                continue;
            }
            // Includes expand arrows, enabled checkboxes, rename boxes, value
            // editors, collection actions, splitters and collection drag handles.
            if (node is ButtonBase or TextBoxBase or Stride.Core.Presentation.Controls.TextBoxBase or Selector or Thumb or Slider ||
                node is FrameworkElement { Cursor: var cursor } && cursor == Cursors.SizeAll)
                return null;
            if (node is FrameworkElement element &&
                element.Name is "PART_Name" or "PropertyNameBlock" or "HeaderTextBlock" or "HeaderDockPanel")
                header = true;
        }
        return null;
    }

    private static DependencyObject? Parent(DependencyObject node)
        => node is Visual or Visual3D ? VisualTreeHelper.GetParent(node)
            : node is FrameworkContentElement content ? content.Parent
            : LogicalTreeHelper.GetParent(node);

    private static void OnComponentMenu(object sender, ContextMenuEventArgs e)
    {
        var row = FindHeaderItem(e.OriginalSource as DependencyObject, out _);
        if (row?.DataContext is not NodeViewModel { NodeValue: EntityComponent component } ||
            row.ContextMenu is not { } menu || ForEditorWindow(Window.GetWindow(row)) is not { } browser ||
            browser.assetView?.Session is not { } session ||
            ComponentScript.Find(session, component.GetType()) is not { } script) return;

        var item = new MenuItem { Header = "Open Script" };
        item.Click += async (_, _) =>
        {
            try { await session.ServiceProvider.Get<IAssetEditorsManager>().OpenAssetEditorWindow(script); }
            catch (Exception error) { GlobalLogger.GetLogger("Property Grid").Error($"Could not open {script.Url}.", error); }
        };
        menu.Items.Add(item);
        var location = new MenuItem { Header = "Go to file location" };
        location.Click += (_, _) => browser.RevealResult(script);
        menu.Items.Add(location);
        menu.Closed += Remove;
        void Remove(object? source, RoutedEventArgs args)
        {
            menu.Closed -= Remove;
            menu.Items.Remove(item);
            menu.Items.Remove(location);
        }
    }

    public void Dispose()
    {
        if (assetView != null)
        {
            assetView.PropertyChanged -= SearchPropertyChanged;
            assetView.FilteredContent.CollectionChanged -= SearchRowsChanged;
            assetView.SelectedLocations.CollectionChanged -= SearchLocationChanged;
        }
        pendingReveal?.Abort();
        foreach (var list in originalTileBindings.Keys.ToArray()) DetachResultTiles(list);
        foreach (var pane in searchButtons.Keys.ToArray()) DetachSearchButton(pane);
        folderHistory?.Dispose();
        projectFolders?.Dispose();
        Owner.RemoveHandler(Mouse.PreviewMouseDownEvent, handler);
        Owner.RemoveHandler(PropertyView.PrepareItemEvent, new EventHandler<PropertyViewItemEventArgs>(OnPrepareProperty));
        pendingBranches.Clear();
        foreach (var anchor in collapseAnchors.Values.ToArray()) anchor.Release();
        foreach (var tree in hierarchyStyles.Keys.ToArray()) DetachHierarchy(tree);
        Owner.Resources.Remove(HierarchyOwnerKey);
        Owner.ClearValue(SizeArrowsProperty);
        Owner.Resources.MergedDictionaries.Remove(arrowResources);
    }
}
