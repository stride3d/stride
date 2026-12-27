// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Xunit;
using Stride.Core.Presentation.Controls;

namespace Stride.Core.Presentation.Tests
{
    public class TestVirtualizingTilePanel
    {
        /// <summary>
        /// Tests that a layout that runs while WPF removes the tiles one by one neither fails nor loses the new tiles.
        /// </summary>
        [Fact]
        public async Task TestResizeWhileItemsRefresh()
        {
            const int itemCount = 12;
            var dispatcher = await WindowManagerHelper.CreateUIThread();
            try
            {
                // An exception of the nested layout goes through native code: unhandled, it would end the test process.
                Exception layoutException = null;
                dispatcher.UnhandledException += (_, e) =>
                {
                    layoutException = e.Exception;
                    e.Handled = true;
                };

                Window window = null;
                TileList list = null;
                await dispatcher.InvokeAsync(() =>
                {
                    list = new TileList
                    {
                        ItemsSource = Enumerable.Range(0, itemCount).ToList(),
                        ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingTilePanel))),
                    };
                    ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
                    window = new Window { Content = list, Width = 420, Height = 500, ShowActivated = false, ShowInTaskbar = false };
                    window.Show();
                }).Task;

                // ApplicationIdle runs after the pending layouts.
                var resized = false;
                await dispatcher.InvokeAsync(() =>
                {
                    Assert.Equal(itemCount, CountTiles(list));
                    list.TileRemoved = () =>
                    {
                        list.TileRemoved = null;
                        window.Width = 640;
                        resized = true;
                    };
                    list.Items.Refresh();
                }, DispatcherPriority.ApplicationIdle).Task;

                await dispatcher.InvokeAsync(() =>
                {
                    Assert.True(resized);
                    Assert.Null(layoutException);
                    Assert.Equal(itemCount, CountTiles(list));
                    window.Close();
                }, DispatcherPriority.ApplicationIdle).Task;
            }
            finally
            {
                WindowManagerHelper.ShutdownUIThread(dispatcher);
            }
        }

        private static int CountTiles(ItemsControl list)
            => Enumerable.Range(0, list.Items.Count).Count(i => list.ItemContainerGenerator.ContainerFromIndex(i) is Tile tile && VisualTreeHelper.GetParent(tile) is VirtualizingTilePanel);

        private sealed class TileList : ListBox
        {
            public Action TileRemoved { get; set; }

            protected override DependencyObject GetContainerForItemOverride() => new Tile(this);
        }

        private sealed class Tile(TileList list) : ListBoxItem
        {
            protected override void OnVisualParentChanged(DependencyObject oldParent)
            {
                base.OnVisualParentChanged(oldParent);
                if (oldParent != null)
                    list.TileRemoved?.Invoke();
            }
        }
    }
}
