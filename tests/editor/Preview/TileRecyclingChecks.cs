using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Stride.Core.Assets.Editor.View.Controls;
using Stride.Core.Presentation.Controls;
using Stride.GameStudio.Preview;

internal static class TileRecyclingChecks
{
    private sealed record Asset(string Name, DrawingImage Thumbnail)
    {
        public double TileThumbnailSize => 32;
    }

    internal static void Run()
    {
        var assets = Enumerable.Range(0, 80).Select(i => new Asset($"Tile {i}", new DrawingImage())).ToArray();
        var collection = new ObservableCollection<Asset>(assets);
        var source = CollectionViewSource.GetDefaultView(collection);
        using var tiles = new AssetResultTiles(source, Dispatcher.CurrentDispatcher);
        var panel = new VirtualizingTilePanel { ItemSlotSize = new Size(72, 60), MinimumItemSpacing = 4 };
        var visual = new FrameworkElementFactory(typeof(StackPanel));
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(Asset.Name)));
        var image = new FrameworkElementFactory(typeof(Image));
        image.SetBinding(Image.SourceProperty, new Binding(nameof(Asset.Thumbnail)));
        image.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(Asset.TileThumbnailSize)));
        visual.AppendChild(label);
        visual.AppendChild(image);
        var viewer = new FrameworkElementFactory(typeof(ScrollViewer));
        viewer.SetValue(ScrollViewer.CanContentScrollProperty, true);
        viewer.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        var list = new EditableContentListBox
        {
            ItemsSource = tiles.Items, ItemsPanel = RecyclingAssetTilePanel.CreateTemplate(panel, tiles),
            Template = new ControlTemplate(typeof(EditableContentListBox)) { VisualTree = viewer },
            ItemTemplate = new DataTemplate { VisualTree = visual }
        };
        var window = new Window { Width = 360, Height = 190, Left = -20000, Top = -20000,
            Content = list, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            Drain();
            var first = Rows();
            // Reproduce the editor's local themed folder icon masking the template binding.
            foreach (var row in first.Values)
                StatusBarChrome.Descendants(row).OfType<Image>().Single().Source = new DrawingImage();
            list.SelectedItem = assets[0];
            source.Filter = x => Array.IndexOf(assets, x) >= 40;
            Drain();
            var second = Rows();
            if (second.Count == 0 || second.Values.Any(r => !first.Values.Contains(r)))
                throw new Exception("A complete page change must reuse the available tile containers.");
            var livePanel = StatusBarChrome.Descendants(list).OfType<RecyclingAssetTilePanel>().Single();
            foreach (var offset in new[] { 0.0, 36.5 })
            {
                livePanel.SetVerticalOffset(offset);
                Drain();
                var native = VisibleTiles();
                int nativeCount = livePanel.Children.Count;
                livePanel.SetValue(RecyclingAssetTilePanel.FilterFocusedProperty, true);
                Drain();
                if (!VisibleTiles().SequenceEqual(native) || (offset == 0 && livePanel.Children.Count >= nativeCount))
                    throw new Exception("Search must skip the fully clipped row and preserve every visible tile and its bounds.");
                livePanel.ClearValue(RecyclingAssetTilePanel.FilterFocusedProperty);
                Drain();
                if (livePanel.Children.Count != nativeCount) throw new Exception("Leaving search must restore native lookahead.");
            }
            livePanel.SetVerticalOffset(0);
            Drain();
            second = Rows();
            collection.Move(45, 40);
            Drain();
            if (!ReferenceEquals(list.Items[0], assets[45]) || list.ItemContainerGenerator.ContainerFromIndex(0) != second[assets[45]] ||
                !livePanel.Children.Cast<EditableContentListBoxItem>().Select(row => row.Content).SequenceEqual(list.Items.Cast<object>().Take(second.Count)))
                throw new Exception("Reordering matching assets must preserve container identity and visual order.");
            collection.Move(75, 40);
            Drain();
            if (!Rows().ContainsKey(assets[75]) || livePanel.Children.Count != second.Count)
                throw new Exception("Moving an offscreen asset into view left the wrong tiles attached.");
            livePanel.SetVerticalOffset(livePanel.ExtentHeight);
            Drain();
            var bottom = Rows();
            if (bottom.Keys.Intersect(second.Keys).Any() || !bottom.Values.Any(second.Values.Contains))
                throw new Exception("Scrolling to the end did not recycle viewport tiles.");
            source.Filter = _ => false;
            Drain();
            if (list.Items.Count != 0) throw new Exception("Empty search must clear the viewport.");
            source.Filter = null;
            Drain();
            if (Rows().Count == 0) throw new Exception("Clearing the filter must restore the tiles.");

            (object Content, Rect Bounds)[] VisibleTiles()
            {
                var clip = new Rect(0, 0, livePanel.ViewportWidth, livePanel.ViewportHeight);
                return livePanel.Children.Cast<EditableContentListBoxItem>()
                    .Select(row => (row.Content, Bounds: new Rect(row.TranslatePoint(new Point(), livePanel), row.RenderSize)))
                    .Where(tile => Rect.Intersect(clip, tile.Bounds) is { IsEmpty: false, Width: > 0, Height: > 0 })
                    .ToArray();
            }
        }
        finally { window.Close(); }

        void Drain() => window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

        Dictionary<Asset, EditableContentListBoxItem> Rows()
        {
            var rows = new Dictionary<Asset, EditableContentListBoxItem>();
            foreach (var item in list.Items.Cast<Asset>())
            {
                if (list.ItemContainerGenerator.ContainerFromItem(item) is not EditableContentListBoxItem row) continue;
                var parts = StatusBarChrome.Descendants(row).ToArray();
                if (!ReferenceEquals(row.DataContext, item) || !ReferenceEquals(row.Content, item) || row.IsSelected != list.SelectedItems.Contains(item) ||
                    row.IsEditing || !parts.OfType<TextBlock>().Any(t => t.Text == item.Name) ||
                    !parts.OfType<Image>().Any(i => i.Source == item.Thumbnail))
                    throw new Exception($"Stale recycled content for {item.Name}.");
                rows.Add(item, row);
            }
            return rows;
        }
    }
}
