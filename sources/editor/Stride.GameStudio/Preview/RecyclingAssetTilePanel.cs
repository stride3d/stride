using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Stride.Core.Assets.Editor.View;
using Stride.Core.Assets.Editor.View.Behaviors;
using Stride.Core.Assets.Editor.View.Controls;
using Stride.Core.Presentation.Controls;
using Stride.Core.Presentation.Themes;
using Stride.Core.Assets.Editor.ViewModel;

namespace Stride.GameStudio.Preview;

/// <summary>Stride's wrapped tile layout with WPF container recycling for Asset View.</summary>
internal sealed class RecyclingAssetTilePanel : VirtualizingTilePanel
{
    private static readonly DependencyProperty ResultsProperty = DependencyProperty.Register(
        "Results", typeof(AssetResultTiles), typeof(RecyclingAssetTilePanel));
    internal static readonly DependencyProperty FilterFocusedProperty = DependencyProperty.Register(
        "FilterFocused", typeof(bool), typeof(RecyclingAssetTilePanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    private AssetResultTiles? subscribed;
    private static readonly AssetBadgeContent BadgeContent = new();
    private static readonly BooleanToVisibilityConverter BadgeVisibility = new();
    // The leading children follow generator order. Recycled visuals stay attached
    // at the end until this layout pass knows which ones it can reuse.
    private int recycledChildren;
    private int RealizedCount => InternalChildren.Count - recycledChildren;

    public RecyclingAssetTilePanel()
    {
        Loaded += (_, _) =>
        {
            if (subscribed != null || GetValue(ResultsProperty) is not AssetResultTiles results) return;
            subscribed = results;
            results.BeforeChange += BeforeResultsChange;
        };
        Unloaded += (_, _) =>
        {
            if (subscribed != null) subscribed.BeforeChange -= BeforeResultsChange;
            subscribed = null;
        };
    }

    internal static ItemsPanelTemplate CreateTemplate(VirtualizingTilePanel original, AssetResultTiles results)
    {
        var factory = new FrameworkElementFactory(typeof(RecyclingAssetTilePanel));
        factory.SetValue(ResultsProperty, results);
        for (DependencyObject? parent = original; parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not AssetViewUserControl pane) continue;
            if (pane.FindName("FilterSearchComboBox") is UIElement filter)
                factory.SetBinding(FilterFocusedProperty, new Binding(nameof(IsKeyboardFocusWithin)) { Source = filter });
            break;
        }
        var navigation = new Stride.Core.Presentation.Interactivity.BehaviorCollection();
        foreach (var behavior in Microsoft.Xaml.Behaviors.Interaction.GetBehaviors(original))
            navigation.Add((Microsoft.Xaml.Behaviors.Behavior)behavior.Clone());
        if (navigation.Count != 0)
            factory.SetValue(Stride.Core.Presentation.Interactivity.Interaction.BehaviorsProperty, navigation);
        foreach (var property in new[] { OrientationProperty, ItemSlotSizeProperty, MinimumItemSpacingProperty, MaximumItemSpacingProperty })
        {
            if (BindingOperations.GetBindingBase(original, property) is { } binding)
                factory.SetBinding(property, binding);
            else factory.SetValue(property, original.GetValue(property));
        }
        return new ItemsPanelTemplate(factory);
    }

    internal static void SwapTemplate(EditableContentListBox list, ItemsPanelTemplate template)
    {
        var presenter = StatusBarChrome.Descendants(list).OfType<ItemsPresenter>().FirstOrDefault();
        list.SetCurrentValue(ItemsControl.ItemsPanelProperty, template);
        if (presenter == null) return;
        presenter.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(presenter) == 0 || VisualTreeHelper.GetChild(presenter, 0) is not VirtualizingTilePanel current) return;
        // The ScrollViewer survives a template change. Its thumbnail priority handler
        // caches the panel on list load, so redirect it before the next ScrollChanged.
        foreach (var behavior in Microsoft.Xaml.Behaviors.Interaction.GetBehaviors(list).OfType<TilePanelThumbnailPrioritizationBehavior>())
            ThumbnailPanel(behavior) = current;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "panel")]
    private static extern ref VirtualizingTilePanel ThumbnailPanel(TilePanelThumbnailPrioritizationBehavior behavior);

    // The 4.4.1 panel's arrangement, scrolling and keyboard navigation share these metrics.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ItemCount")]
    private static extern void SetItemCount(VirtualizingTilePanel panel, int value);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ItemsPerLine")]
    private static extern void SetItemsPerLine(VirtualizingTilePanel panel, int value);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lineCount")]
    private static extern ref int LineCount(VirtualizingTilePanel panel);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UpdateScrollInfo")]
    private static extern void UpdateScrollInfo(VirtualizingTilePanel panel, Size available);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "MoveVisualChild")]
    private static extern void MoveBefore(UIElementCollection children, Visual child, Visual? next);

    protected override void OnClearChildren()
    {
        recycledChildren = 0;
        base.OnClearChildren();
    }

    // WPF forgets the generator position as soon as the source removes an item.
    // Return departing rows while they still have a valid association.
    private void BeforeResultsChange(HashSet<object> wanted)
    {
        for (int i = RealizedCount - 1; i >= 0; i--)
        {
            if (InternalChildren[i] is EditableContentListBoxItem row && !wanted.Contains(row.Content))
                Release(i);
        }
    }

    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren;
        if (ItemsControl.GetItemsOwner(this) is not { } owner || ItemContainerGenerator is not IRecyclingItemContainerGenerator generator)
            return base.MeasureOverride(available);
        bool vertical = Orientation == Orientation.Vertical;
        double cross = vertical ? available.Width : available.Height;
        double slot = vertical ? ItemSlotSize.Width : ItemSlotSize.Height;
        if (!double.IsFinite(cross)) throw new InvalidOperationException("The tile panel needs a finite size across its rows.");
        int stride = vertical ? (int)(slot + MinimumItemSpacing) : (int)Math.Ceiling(slot + MinimumItemSpacing);
        int count = owner.Items.Count;
        int perLine = Math.Clamp((int)Math.Ceiling(cross - MinimumItemSpacing) / stride, 1, Math.Max(1, count));
        int lines = (count + perLine - 1) / perLine;
        SetItemCount(this, count);
        SetItemsPerLine(this, perLine);
        LineCount(this) = lines;
        UpdateScrollInfo(this, available);
        GetVisibilityRange(available, out int first, out int last);
        // Stride's arrow-key handler focuses the next container synchronously.
        // Keep its lookahead while navigating. When typing in the filter we only
        // need the lines that can intersect the viewport, including partial lines.
        if ((bool)GetValue(FilterFocusedProperty))
        {
            double end = vertical ? VerticalOffset + available.Height : HorizontalOffset + available.Width;
            double pitch = (vertical ? ItemSlotSize.Height : ItemSlotSize.Width) + MinimumItemSpacing;
            int visibleLines = (int)Math.Min(lines, Math.Floor(end / pitch) + 1);
            last = Math.Min(last, visibleLines * perLine - 1);
        }

        for (int i = RealizedCount - 1; i >= 0; i--)
        {
            int index = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index < first || index > last) Release(i);
        }

        if (first <= last)
        {
            var start = generator.GeneratorPositionFromIndex(first);
            int childIndex = start.Index + (start.Offset == 0 ? 0 : 1);
            using (generator.StartAt(start, GeneratorDirection.Forward, true))
            {
                for (int i = first; i <= last; i++, childIndex++)
                {
                    var child = (UIElement)generator.GenerateNext(out _);
                    if (childIndex >= RealizedCount || !ReferenceEquals(children[childIndex], child))
                    {
                        bool stayedAttached = VisualTreeHelper.GetParent(child) == this;
                        bool wasRecycled = stayedAttached && children.IndexOf(child) >= RealizedCount;
                        if (stayedAttached)
                        {
                            MoveBefore(children, child, children[childIndex]);
                            if (wasRecycled) recycledChildren--;
                        }
                        else InsertInternalChild(childIndex, child);
                        if (!stayedAttached || wasRecycled) generator.PrepareItemContainer(child);
                        // Stride normally themes vector thumbnails on Image.Loaded.
                        // A row rebound in place keeps its loaded visual tree.
                        if (wasRecycled && child is EditableContentListBoxItem { Content: SessionObjectViewModel } &&
                            FindThumbnail(child) is { Source: DrawingImage drawing } thumbnail)
                        {
                            var theme = IconThemeSelector.GetIconTheme(ThemeController.CurrentTheme.GetThemeBase());
                            thumbnail.SetCurrentValue(Image.SourceProperty,
                                new DrawingImage(ImageThemingUtilities.TransformDrawing(drawing.Drawing, theme, true)));
                        }
                    }
                    child.Measure(ItemSlotSize);
                }
            }
        }
        if (recycledChildren > 0)
        {
            RemoveInternalChildRange(RealizedCount, recycledChildren);
            recycledChildren = 0;
        }
        return vertical ? new Size(available.Width, lines * ItemSlotSize.Height) : new Size(lines * ItemSlotSize.Width, available.Height);
    }

    private void Release(int childIndex)
    {
        var position = new GeneratorPosition(childIndex, 0);
        var row = (EditableContentListBoxItem)InternalChildren[childIndex];
        if (row.IsEditing || row.IsKeyboardFocusWithin || row.IsMouseCaptureWithin)
        {
            ItemContainerGenerator.Remove(position, 1);
            RemoveInternalChildRange(childIndex, 1);
        }
        else
        {
            if (row.Content is AssetViewModel && (bool)GetValue(FilterFocusedProperty))
                KeepAssetBadgeTemplate(row);
            // GameStudio can replace a drawing thumbnail with a local themed image.
            // Remove that override so the template binding follows the next item.
            var thumbnail = FindThumbnail(row);
            if (thumbnail?.ReadLocalValue(Image.SourceProperty) is DrawingImage)
                thumbnail.ClearValue(Image.SourceProperty);
            ((IRecyclingItemContainerGenerator)ItemContainerGenerator).Recycle(position, 1);
            MoveBefore(InternalChildren, row, null);
            recycledChildren++;
        }
    }

    private static Image? FindThumbnail(UIElement row) => StatusBarChrome.Descendants(row).OfType<Image>()
        .FirstOrDefault(image => BindingOperations.GetBinding(image, WidthProperty)?.Path?.Path == "TileThumbnailSize");

    private static readonly DataTemplateKey AssetBadgeKey = new(typeof(AssetViewModel));
    private static readonly DataTemplateKey EmptyBadgeKey = new(typeof(SessionObjectViewModel));

    private static void KeepAssetBadgeTemplate(EditableContentListBoxItem row)
    {
        // The native badge host swaps a command/status grid for an empty template
        // on folders. Keep that same grid on the recycled tile for its next asset.
        foreach (var control in StatusBarChrome.Descendants(row).OfType<ContentControl>())
        {
            if (control.GetType() != typeof(ContentControl) || control.Resources[AssetBadgeKey] is not DataTemplate badges ||
                !control.Resources.Contains(EmptyBadgeKey)) continue;
            if (control.ContentTemplate != null) return;
            control.ContentTemplate = badges;
            control.SetBinding(ContentControl.ContentProperty, new Binding { Converter = BadgeContent });
            control.SetBinding(VisibilityProperty, new Binding(nameof(ContentControl.HasContent))
                { Source = control, Converter = BadgeVisibility });
            return;
        }
    }

    private sealed class AssetBadgeContent : IValueConverter
    {
        public object? Convert(object value, Type type, object parameter, CultureInfo culture) => value as AssetViewModel;
        public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
