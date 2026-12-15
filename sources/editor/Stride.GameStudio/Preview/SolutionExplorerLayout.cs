using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Stride.Core.Assets.Editor.ViewModel;
using ExplorerTree = Stride.Core.Presentation.Controls.TreeView;
using ExplorerRow = Stride.Core.Presentation.Controls.TreeViewItem;

namespace Stride.GameStudio.Preview;

/// <summary>Reveals the current folder without changing the user's project tree.</summary>
internal sealed class SolutionExplorerLayout : IDisposable
{
    private readonly ExplorerTree tree;
    private readonly AssetCollectionViewModel browser;
    private DispatcherOperation? reveal;

    internal static SolutionExplorerLayout? Attach(ExplorerTree tree) =>
        SessionViewModel.Instance?.ActiveAssetView is { } browser ? new(tree, browser) : null;

    private SolutionExplorerLayout(ExplorerTree tree, AssetCollectionViewModel browser)
    {
        this.tree = tree;
        this.browser = browser;
        tree.IsVisibleChanged += OnExplorerVisible;
        QueueReveal();
    }

    private void OnExplorerVisible(object sender, DependencyPropertyChangedEventArgs e) => QueueReveal();

    internal void QueueReveal()
    {
        if (!tree.IsVisible || reveal is { Status: DispatcherOperationStatus.Pending }) return;
        // The native selection binding and our restored folder history settle before layout.
        reveal = tree.Dispatcher.InvokeAsync(() =>
        {
            if (!tree.IsVisible) return;
            tree.IsVisibleChanged -= OnExplorerVisible;
            RevealFolders();
        }, DispatcherPriority.ContextIdle);
    }

    private void RevealFolders()
    {
        ExplorerRow? last = null;
        foreach (var folder in browser.SelectedLocations.OfType<IChildViewModel>().ToArray())
        {
            var path = new Stack<IChildViewModel>();
            for (var part = folder; part != null; part = part.GetParent()) path.Push(part);
            ItemsControl parent = tree;
            while (path.TryPop(out var item))
            {
                parent.UpdateLayout();
                if (parent.ItemContainerGenerator.ContainerFromItem(item) is not ExplorerRow row) break;
                if (path.Count == 0)
                {
                    row.SetCurrentValue(ExplorerRow.IsSelectedProperty, true);
                    last = row;
                }
                else row.SetCurrentValue(ExplorerRow.IsExpandedProperty, true);
                parent = row;
            }
        }
        // A folder row includes its expanded subtree. Scroll only its header into view.
        last?.BringIntoView(new Rect(0, 0, 1, 1));
    }

    public void Dispose()
    {
        reveal?.Abort();
        tree.IsVisibleChanged -= OnExplorerVisible;
    }
}
