using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SnowyRiver.ComponentModel.NotifyPropertyChanged;

public class ObservableCollectionEx<T> : ObservableCollection<T>
{
    private static readonly NotifyCollectionChangedEventArgs ResetNotification = new(NotifyCollectionChangedAction.Reset);
    private static readonly PropertyChangedEventArgs CountNotification = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerNotification = new("Item[]");
    private readonly List<BulkOperationDisposable> _bulkOperations = [];
    private NotifyCollectionChangedEventArgs? _pendingCollectionChange;
    private List<PropertyChangedEventArgs>? _pendingPropertyChanges;

    #region 批量操作控制

    /// <summary>
    /// 开始批量操作，集合和属性通知延迟到所有批量操作结束后发送。
    /// </summary>
    public IDisposable BeginBulkOperation()
    {
        var operation = new BulkOperationDisposable(this);
        _bulkOperations.Add(operation);
        return operation;
    }

    /// <summary>
    /// 结束最近开始且尚未结束的批量操作。
    /// </summary>
    public void EndBulkOperation()
    {
        if (_bulkOperations.Count > 0)
        {
            _bulkOperations[^1].Dispose();
        }
    }

    private void CompleteBulkOperation(BulkOperationDisposable operation)
    {
        if (!_bulkOperations.Remove(operation) || _bulkOperations.Count > 0) return;

        var propertyChanges = _pendingPropertyChanges;
        var collectionChange = _pendingCollectionChange;
        _pendingPropertyChanges = null;
        _pendingCollectionChange = null;

        if (propertyChanges is not null)
        {
            foreach (var change in propertyChanges)
            {
                base.OnPropertyChanged(change);
            }
        }

        if (collectionChange is not null)
        {
            OnCollectionChanged(collectionChange);
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (_bulkOperations.Count == 0)
        {
            base.OnPropertyChanged(e);
            return;
        }

        var changes = _pendingPropertyChanges ??= [];
        foreach (var change in changes)
        {
            if (change.PropertyName == e.PropertyName) return;
        }
        changes.Add(e);
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (_bulkOperations.Count > 0)
        {
            _pendingCollectionChange = _pendingCollectionChange is null ? e : ResetNotification;
        }
        else
        {
            base.OnCollectionChanged(e);
        }
    }

    #endregion

    #region 批量操作方法

    /// <summary>
    /// 批量添加项目
    /// </summary>
    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var snapshot = items.ToArray();
        if (snapshot.Length == 0) return;

        using (BeginBulkOperation())
        {
            AppendItems(snapshot);
        }
    }

    /// <summary>
    /// 批量插入项目
    /// </summary>
    public void InsertRange(int startIndex, IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (startIndex < 0 || startIndex > Count)
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        var snapshot = items.ToArray();
        if (snapshot.Length == 0) return;

        using (BeginBulkOperation())
        {
            if (TryInsertRange(startIndex, snapshot)) return;

            var index = startIndex;
            foreach (var item in snapshot)
            {
                Insert(index, item);
                index++;
            }
        }
    }

    /// <summary>
    /// 批量移除指定的项目
    /// </summary>
    public int RemoveRange(IEnumerable<T> items)
    {
        if (items == null) throw new ArgumentNullException(nameof(items));

        var removedCount = 0;
        using (BeginBulkOperation())
        {
            removedCount += items.ToList().Count(Remove);
        }
        return removedCount;
    }

    /// <summary>
    /// 按条件移除项目
    /// </summary>
    public int RemoveAll(Func<T, bool> predicate)
    {
        if (predicate == null) throw new ArgumentNullException(nameof(predicate));

        var itemsToRemove = FindMatchingItems(predicate);
        var removedCount = 0;
        using (BeginBulkOperation())
        {
            foreach (var (item, originalIndex) in itemsToRemove)
            {
                var index = FindCurrentIndex(item, originalIndex - removedCount);
                if (index < 0) continue;

                RemoveAt(index);
                removedCount++;
            }
        }
        return removedCount;
    }

    /// <summary>
    /// 按索引范围移除项目
    /// </summary>
    public int RemoveRange(int startIndex, int count)
    {
        if (startIndex < 0 || startIndex > Count)
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        if (count < 0 || count > Count - startIndex)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return 0;

        using (BeginBulkOperation())
        {
            if (GetListForRangeChange(count) is { } list)
            {
                CheckReentrancy();
                list.RemoveRange(startIndex, count);
                NotifyRangeChanged();
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    RemoveAt(startIndex);
                }
            }
        }
        return count;
    }

    /// <summary>
    /// 按条件更新项目
    /// </summary>
    public int UpdateAll(Func<T, bool> predicate, Action<T> updateAction)
    {
        if (predicate == null) throw new ArgumentNullException(nameof(predicate));
        if (updateAction == null) throw new ArgumentNullException(nameof(updateAction));

        var itemsToUpdate = FindMatchingItems(predicate);
        var updatedCount = 0;

        using (BeginBulkOperation())
        {
            foreach (var (item, originalIndex) in itemsToUpdate)
            {
                try
                {
                    updateAction(item);
                }
                catch
                {
                    // An update can change the item before throwing.
                    OnCollectionChanged(ResetNotification);
                    throw;
                }
                updatedCount++;

                var index = FindCurrentIndex(item, originalIndex);
                if (index >= 0)
                {
                    OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                        NotifyCollectionChangedAction.Replace, item, item, index));
                }
            }
        }

        return updatedCount;
    }

    /// <summary>
    /// 按条件替换项目
    /// </summary>
    public int ReplaceAll(Func<T, bool> predicate, Func<T, T> replacement)
    {
        if (predicate == null) throw new ArgumentNullException(nameof(predicate));
        if (replacement == null) throw new ArgumentNullException(nameof(replacement));

        var itemsToReplace = FindMatchingItems(predicate);
        var replacedCount = 0;

        using (BeginBulkOperation())
        {
            foreach (var (item, originalIndex) in itemsToReplace)
            {
                var index = FindCurrentIndex(item, originalIndex);
                if (index < 0) continue;

                var newItem = replacement(item);
                index = FindCurrentIndex(item, index);
                if (index < 0) continue;

                this[index] = newItem;
                replacedCount++;
            }
        }

        return replacedCount;
    }

    /// <summary>
    /// 按条件查找项目
    /// </summary>
    public List<T> FindAll(Func<T, bool> predicate)
    {
        return predicate == null ? throw new ArgumentNullException(nameof(predicate)) : this.Where(predicate).ToList();
    }

    /// <summary>
    /// 按条件查找第一个匹配的项目
    /// </summary>
    public T? FindFirst(Func<T, bool> predicate)
    {
        return predicate == null ? throw new ArgumentNullException(nameof(predicate)) : this.FirstOrDefault(predicate);
    }

    /// <summary>
    /// 判断是否存在满足条件的项目
    /// </summary>
    public bool Exists(Func<T, bool> predicate)
    {
        if (predicate == null) throw new ArgumentNullException(nameof(predicate));
        return this.Any(predicate);
    }

    /// <summary>
    /// 统计满足条件的项目数量
    /// </summary>
    public int CountBy(Func<T, bool> predicate)
    {
        return predicate == null ? throw new ArgumentNullException(nameof(predicate)) : this.Count(predicate);
    }

    /// <summary>
    /// 对整个集合执行排序
    /// </summary>
    public void Sort(Comparison<T?>? comparison = null)
    {
        if (Count < 2) return;

        using (BeginBulkOperation())
        {
            var ordered = comparison != null
                ? this.OrderBy(x => x, new ComparisonComparer<T>(comparison))
                : this.OrderBy(x => x);
            var sorted = ordered.ToArray();

            Clear();
            AppendItems(sorted);
        }
    }

    /// <summary>
    /// 重置整个集合
    /// </summary>
    public void Reset(IEnumerable<T>? newItems)
    {
        // The base collection copies the array into its storage before dispatching the batch notifications.
        var snapshot = newItems is T[] array && GetType() == typeof(ObservableCollectionEx<T>)
            ? array
            : newItems?.ToArray() ?? [];
        if (Count == 0 && snapshot.Length == 0) return;

        using (BeginBulkOperation())
        {
            Clear();
            AppendItems(snapshot);
        }
    }

    #endregion

    #region 辅助类

    private void AppendItems(T[] snapshot)
    {
        if (TryInsertRange(Count, snapshot)) return;

        foreach (var item in snapshot)
        {
            Add(item);
        }
    }

    private bool TryInsertRange(int index, T[] snapshot)
    {
        if (GetListForRangeChange(snapshot.Length) is not { } list) return false;

        CheckReentrancy();
        list.InsertRange(index, snapshot);
        NotifyRangeChanged();
        return true;
    }

    // Preserve virtual item hooks for derived collections.
    private List<T>? GetListForRangeChange(int count)
        => count > 1 && GetType() == typeof(ObservableCollectionEx<T>) ? Items as List<T> : null;

    private void NotifyRangeChanged()
    {
        OnPropertyChanged(CountNotification);
        OnPropertyChanged(IndexerNotification);
        OnCollectionChanged(ResetNotification);
    }

    private List<(T Item, int Index)> FindMatchingItems(Func<T, bool> predicate)
        => this.Select((item, index) => (Item: item, Index: index))
            .Where(entry => predicate(entry.Item))
            .ToList();

    private int FindCurrentIndex(T item, int preferredIndex)
    {
        if (preferredIndex >= 0 && preferredIndex < Count && IsSameItem(Items[preferredIndex], item))
            return preferredIndex;

        // A callback may have moved the item. Rows with equal values can be distinct instances.
        if (typeof(T).IsValueType) return IndexOf(item);

        for (var index = 0; index < Count; index++)
        {
            if (ReferenceEquals(Items[index], item)) return index;
        }
        return -1;
    }

    private static bool IsSameItem(T first, T second)
        => typeof(T).IsValueType ? EqualityComparer<T>.Default.Equals(first, second) : ReferenceEquals(first, second);

    private sealed class BulkOperationDisposable(ObservableCollectionEx<T> collection) : IDisposable
    {
        private ObservableCollectionEx<T>? _collection = collection;

        public void Dispose()
        {
            var owner = _collection;
            _collection = null;
            owner?.CompleteBulkOperation(this);
        }
    }

    private class ComparisonComparer<TItem>(Comparison<TItem?>? comparison) : IComparer<TItem>
    {
        public int Compare(TItem? x, TItem? y)
        {
            return comparison?.Invoke(x, y) ?? 0;
        }
    }

    #endregion
}
