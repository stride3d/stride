using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Threading;

namespace Stride.GameStudio.Preview;

/// <summary>Preserves native result order and tile containers across collection-view resets.</summary>
internal sealed class AssetResultTiles : IDisposable
{
    private readonly ICollectionView source;
    private readonly Dispatcher dispatcher;
    private readonly ObservableCollection<object> items = [];
    private DispatcherOperation? pending;
    internal ReadOnlyObservableCollection<object> Items { get; }
    internal event Action<HashSet<object>>? BeforeChange;

    internal AssetResultTiles(ICollectionView source, Dispatcher dispatcher)
    {
        this.source = source;
        this.dispatcher = dispatcher;
        Items = new(items);
        Synchronize();
        source.CollectionChanged += SourceChanged;
    }

    private void SourceChanged(object? sender, NotifyCollectionChangedEventArgs args) =>
        pending ??= dispatcher.InvokeAsync(Synchronize, DispatcherPriority.DataBind);

    internal void Synchronize()
    {
        if (pending?.Status == DispatcherOperationStatus.Pending) pending.Abort();
        pending = null;
        var next = source.Cast<object>().ToArray();
        if (items.SequenceEqual(next, ReferenceEqualityComparer.Instance)) return;
        var wanted = next.ToHashSet(ReferenceEqualityComparer.Instance);
        BeforeChange?.Invoke(wanted);
        for (int i = items.Count - 1; i >= 0; i--)
            if (!wanted.Contains(items[i])) items.RemoveAt(i);

        // Filtering preserves relative order. A native sort or rename can also move a survivor.
        var retained = items.ToHashSet(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < next.Length; i++)
        {
            var item = next[i];
            if (i < items.Count && ReferenceEquals(items[i], item)) continue;
            if (retained.Contains(item)) items.Move(items.IndexOf(item), i);
            else items.Insert(i, item);
        }
    }

    public void Dispose()
    {
        source.CollectionChanged -= SourceChanged;
        pending?.Abort();
    }
}
