// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Stride.Core.Annotations;

namespace Stride.Core.Presentation.Collections
{
    public class ObservableList<T> : ObservableCollection<T>, IObservableList<T>, IReadOnlyObservableList<T>
    {
        [CollectionAccess(CollectionAccessType.None)]
        public ObservableList()
            : base()
        {
        }

        [CollectionAccess(CollectionAccessType.UpdatedContent)]
        public ObservableList(IEnumerable<T> collection)
            : base(collection)
        {
        }

        [CollectionAccess(CollectionAccessType.None)]
        public ObservableList(int capacity)
            : base(new List<T>(capacity))
        {
        }

        public void AddRange(IEnumerable<T> items)
        {
#if SUPPORT_RANGE_ACTION
            // WPF doesn't support range change from within a ObservableCollection-derived class
            // cf. System.Windows.Data.ListCollectionView vs MS.Internal.Data.EnumerableCollectionView (which is used as a wrapper for other non-derived ObservableCollection)
            // However, we do need to derive from ObservableCollection for Avalonia or some features don't work well (e.g. in tree views)
            var itemList = items.ToList();
            if (Items is List<T> list)
            {
                list.AddRange(itemList);
            }
            else
            {
                foreach (var item in itemList)
                {
                    Items.Add(item);
                }
            }

            if (itemList.Count > 0)
            {
                OnCountPropertyChanged();
                OnIndexerPropertyChanged();
                var arg = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, itemList, Count - itemList.Count);
                OnCollectionChanged(arg);
            }
#else
            foreach (var item in items)
            {
                Add(item);
            }
#endif
        }

        /// <summary>
        /// Removes the items that match, and notifies one reset for all of them.
        /// </summary>
        /// <remarks>
        /// A view that rebuilds on each change (a log viewer) rebuilds once, where removing the items one by one would make it rebuild
        /// for each.
        /// </remarks>
        /// <returns>The number of items removed.</returns>
        [CollectionAccess(CollectionAccessType.ModifyExistingContent)]
        public int RemoveAll(Predicate<T> match)
        {
            CheckReentrancy();
            int removed;
            if (Items is List<T> list)
            {
                removed = list.RemoveAll(match);
            }
            else
            {
                removed = 0;
                for (var i = Items.Count - 1; i >= 0; i--)
                {
                    if (match(Items[i]))
                    {
                        Items.RemoveAt(i);
                        removed++;
                    }
                }
            }

            if (removed > 0)
            {
                OnPropertyChanged(new PropertyChangedEventArgs("Count"));
                OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            }
            return removed;
        }

        [CollectionAccess(CollectionAccessType.Read)]
        public int FindIndex(Predicate<T> match)
        {
            if (Items is List<T> list)
            {
                return list.FindIndex(match);
            }

            for (int i = 0; i < Count; i++)
            {
                if (match(Items[i])) return i;
            }
            return -1;
        }

        [CollectionAccess(CollectionAccessType.ModifyExistingContent)]
        public void RemoveRange(int index, int count)
        {
#if SUPPORT_RANGE_ACTION
            // WPF doesn't support range change from within a ObservableCollection-derived class
            // cf. System.Windows.Data.ListCollectionView vs MS.Internal.Data.EnumerableCollectionView (which is used as a wrapper for other non-derived ObservableCollection)
            // However, we do need to derive from ObservableCollection for Avalonia or some features don't work well (e.g. in tree views)
            var oldItems = Items.Skip(index).Take(count).ToList();
            if (Items is List<T> list)
            {
                list.RemoveRange(index, count);
            }
            else
            {
                // slow algorithm, optimized from collection's end
                for (int i = 1; i <= count; ++i)
                {
                    Items.RemoveAt(index + count - i);
                }
            }

            if (oldItems.Count > 0)
            {
                OnCountPropertyChanged();
                OnIndexerPropertyChanged();
                var arg = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, oldItems, index);
                OnCollectionChanged(arg);
            }
#else
            for (int i = 1; i <= count; ++i)
            {
                RemoveAt(index + count - i);
            }
#endif
        }

        /// <inheritdoc/>
        [CollectionAccess(CollectionAccessType.None)]
        public override string ToString()
        {
            return $"{{ObservableList}} Count = {Count}";
        }

#if SUPPORT_RANGE_ACTION
        /// <summary>
        /// Helper to raise a PropertyChanged event for the Count property
        /// </summary>
        private void OnCountPropertyChanged() => OnPropertyChanged(new PropertyChangedEventArgs("Count"));

        /// <summary>
        /// Helper to raise a PropertyChanged event for the Indexer property
        /// </summary>
        private void OnIndexerPropertyChanged() => OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
#endif
    }
}
