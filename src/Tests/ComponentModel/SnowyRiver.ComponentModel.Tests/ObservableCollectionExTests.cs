using System.Collections.Specialized;
using System.ComponentModel;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;

namespace SnowyRiver.ComponentModel.Tests;

public sealed class ObservableCollectionExTests
{
    [Fact]
    public void ResetSubscriberCanModifyTheCollectionAndRebuildItsMirror()
    {
        var collection = new ObservableCollectionEx<int>();
        var mirror = new List<int>();
        var resetCount = 0;
        collection.CollectionChanged += (_, change) =>
        {
            if (change.Action == NotifyCollectionChangedAction.Reset)
            {
                if (resetCount++ == 0) collection.Insert(0, 5);
                mirror.Clear();
                mirror.AddRange(collection);
            }
            else if (change.Action == NotifyCollectionChangedAction.Add)
            {
                mirror.Insert(change.NewStartingIndex, (int)change.NewItems![0]!);
            }
        };

        collection.AddRange([10, 20]);
        collection.Add(30);

        Assert.Equal([5, 10, 20, 30], mirror);
        Assert.Equal(2, resetCount);
    }

    [Fact]
    public void FailedDerivedPropertyHookResynchronizesOnTheNextChange()
    {
        var collection = new ThrowingPropertyCollection();
        var actions = TrackActions(collection);

        Assert.Throws<InvalidOperationException>(() => collection.Add(10));
        Assert.Empty(actions);
        collection.Add(20);

        Assert.Equal(new[] { 10, 20 }, collection.ToArray());
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void BatchOpenedByAFailingCallbackStillNotifiesWhenItCloses()
    {
        var collection = new ObservableCollectionEx<int>();
        var actions = TrackActions(collection);
        IDisposable? nested = null;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName != nameof(collection.Count)) return;
            nested = collection.BeginBulkOperation();
            collection.Add(20);
            throw new InvalidOperationException("property callback failed");
        };
        ((INotifyPropertyChanged)collection).PropertyChanged += handler;

        Assert.Throws<InvalidOperationException>(() => collection.Add(10));
        ((INotifyPropertyChanged)collection).PropertyChanged -= handler;
        Assert.Empty(actions);
        Assert.NotNull(nested);
        nested.Dispose();

        Assert.Equal([10, 20], collection);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    private sealed class ThrowingPropertyCollection : ObservableCollectionEx<int>
    {
        private bool _throwOnce = true;

        protected override void OnPropertyChanged(PropertyChangedEventArgs e)
        {
            if (_throwOnce && e.PropertyName == "Item[]")
            {
                _throwOnce = false;
                throw new InvalidOperationException("derived property hook failed");
            }
            base.OnPropertyChanged(e);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PropertyCallbackCanChangeTheCollectionWhileNotificationsAreBeingPublished(bool batch)
    {
        var collection = new ObservableCollectionEx<int>();
        var actions = TrackActions(collection);
        var changing = false;
        ((INotifyPropertyChanged)collection).PropertyChanged += (_, args) =>
        {
            if (changing || args.PropertyName != nameof(collection.Count)) return;
            changing = true;
            collection.Add(20);
        };

        if (batch) collection.AddRange([10]);
        else collection.Add(10);

        Assert.Equal(new[] { 10, 20 }, collection);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);

        collection.Add(30);
        Assert.Equal([NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Add], actions);
    }

    [Fact]
    public void FailedPropertyCallbackDoesNotLeaveAChangeForTheNextBatch()
    {
        var collection = new ObservableCollectionEx<int>();
        var actions = TrackActions(collection);
        PropertyChangedEventHandler throwing = (_, _) => throw new InvalidOperationException("callback failed");
        ((INotifyPropertyChanged)collection).PropertyChanged += throwing;
        Assert.Throws<InvalidOperationException>(() => collection.AddRange([10]));
        ((INotifyPropertyChanged)collection).PropertyChanged -= throwing;

        using (collection.BeginBulkOperation()) { }
        Assert.Empty(actions);

        collection.Add(20);
        collection.Add(30);

        Assert.Equal([10, 20, 30], collection);
        Assert.Equal([NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Add], actions);
    }

    [Fact]
    public void NestedBatchesNotifyOnlyAfterTheOuterScopeEnds()
    {
        var collection = new ObservableCollectionEx<int>();
        var events = new List<string>();
        ((INotifyPropertyChanged)collection).PropertyChanged += (_, args) => events.Add(args.PropertyName!);
        collection.CollectionChanged += (_, args) => events.Add(args.Action.ToString());

        using (collection.BeginBulkOperation())
        {
            collection.Add(1);
            collection.AddRange([2, 3]);

            Assert.Empty(events);
            Assert.Equal(new[] { 1, 2, 3 }, collection);
        }

        Assert.Equal(new[] { "Count", "Item[]", "Reset" }, events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinishingAScopeTwiceDoesNotFinishAnotherScope(bool finishManually)
    {
        var collection = new ObservableCollectionEx<int>();
        var actions = TrackActions(collection);
        using var outer = collection.BeginBulkOperation();
        using var inner = collection.BeginBulkOperation();
        collection.Add(1);

        if (finishManually)
        {
            collection.EndBulkOperation();
            inner.Dispose();
            Assert.Empty(actions);
            collection.Add(2);
            outer.Dispose();
        }
        else
        {
            outer.Dispose();
            outer.Dispose();
            Assert.Empty(actions);
            collection.Add(2);
            inner.Dispose();
        }

        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void ResetSnapshotsItsOwnDeferredSource()
    {
        var collection = new ObservableCollectionEx<int> { 1, 2, 3 };
        var actions = TrackActions(collection);

        collection.Reset(collection.Where(value => value % 2 == 0));

        Assert.Equal([2], collection);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResetCopiesArrayContentsBeforeCallbacksCanChangeThem(bool useDerivedCollection)
    {
        int[] items = [2, 3];
        ObservableCollectionEx<int> collection = useDerivedCollection
            ? new TrackingCollection { BeforeClear = () => items[0] = 9 }
            : new ObservableCollectionEx<int>();
        collection.Add(1);
        if (!useDerivedCollection)
            collection.CollectionChanged += (_, _) => items[0] = 9;

        collection.Reset(items);

        Assert.Equal([2, 3], collection);
        Assert.Equal(9, items[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacingContentsUsesDerivedClearAndInsertHooks(bool sort)
    {
        var collection = new TrackingCollection { 3, 1, 2 };
        collection.InsertedIndices.Clear();
        var actions = TrackActions(collection);

        using (collection.BeginBulkOperation())
        {
            if (sort)
                collection.Sort();
            else
                collection.Reset([4, 5, 6]);

            Assert.Empty(actions);
        }

        Assert.Equal(sort ? [1, 2, 3] : [4, 5, 6], collection);
        Assert.Equal(1, collection.Clears);
        Assert.Equal([0, 1, 2], collection.InsertedIndices);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void ResetWithNullClearsAPopulatedCollectionAndNotifiesOnce()
    {
        var collection = new ObservableCollectionEx<int> { 1, 2 };
        var actions = TrackActions(collection);

        collection.Reset(null);

        Assert.Empty(collection);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void SortingPreservesTheOriginalOrderOfEqualRows()
    {
        var first = new RowWithKey(2);
        var second = new RowWithKey(2);
        var lower = new RowWithKey(1);
        var collection = new ObservableCollectionEx<RowWithKey> { first, lower, second };
        var actions = TrackActions(collection);

        collection.Sort((left, right) => left!.Key.CompareTo(right!.Key));

        Assert.Same(lower, collection[0]);
        Assert.Same(first, collection[1]);
        Assert.Same(second, collection[2]);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void FailedSortKeepsTheCollectionIntactAndCanBeRetried()
    {
        var collection = new ObservableCollectionEx<int> { 3, 1, 2 };
        var actions = TrackActions(collection);

        Assert.Throws<InvalidOperationException>(() => collection.Sort((_, _) => throw new InvalidOperationException()));
        Assert.Equal([3, 1, 2], collection);
        Assert.Empty(actions);

        collection.Sort();

        Assert.Equal([1, 2, 3], collection);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddingFromTheSameCollectionUsesASnapshot(bool insert)
    {
        var collection = new ObservableCollectionEx<int> { 1, 2 };
        var actions = TrackActions(collection);

        if (insert)
            collection.InsertRange(1, collection.Select(value => value * 10));
        else
            collection.AddRange(collection);

        Assert.Equal(insert ? [1, 10, 20, 2] : new[] { 1, 2, 1, 2 }, collection);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void NoOpBatchesDoNotNotify()
    {
        var collection = new ObservableCollectionEx<int>();
        var actions = TrackActions(collection);
        var properties = new List<string?>();
        ((INotifyPropertyChanged)collection).PropertyChanged += (_, args) => properties.Add(args.PropertyName);

        collection.EndBulkOperation();
        collection.AddRange([]);
        collection.InsertRange(0, []);
        Assert.Equal(0, collection.RemoveRange([10]));
        Assert.Equal(0, collection.RemoveRange(0, 0));
        collection.Sort();
        collection.Reset(null);

        Assert.Empty(actions);
        Assert.Empty(properties);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedSourceEnumerationKeepsTheCollectionIntact(bool reset)
    {
        var collection = new ObservableCollectionEx<int> { 1 };
        var actions = TrackActions(collection);

        Action update = reset
            ? () => collection.Reset(PartialSource())
            : () => collection.AddRange(PartialSource());
        Assert.Throws<InvalidOperationException>(update);

        Assert.Equal([1], collection);
        Assert.Empty(actions);
    }

    [Fact]
    public void InvalidRemovalCountLeavesTheCollectionIntact()
    {
        var collection = new ObservableCollectionEx<int> { 1, 2, 3 };
        var actions = TrackActions(collection);

        Assert.Throws<ArgumentOutOfRangeException>("count", () => collection.RemoveRange(1, int.MaxValue));

        Assert.Equal(new[] { 1, 2, 3 }, collection);
        Assert.Empty(actions);
    }

    [Theory]
    [InlineData(1, NotifyCollectionChangedAction.Remove)]
    [InlineData(2, NotifyCollectionChangedAction.Reset)]
    public void IndexedRemovalCoalescesNotificationsAndPreservesASingleRemovalIndex(
        int count, NotifyCollectionChangedAction expectedAction)
    {
        var collection = new ObservableCollectionEx<int> { 0, 1, 2, 3, 4 };
        var properties = new List<string?>();
        var changes = new List<NotifyCollectionChangedEventArgs>();
        ((INotifyPropertyChanged)collection).PropertyChanged += (_, args) => properties.Add(args.PropertyName);
        collection.CollectionChanged += (_, args) => changes.Add(args);

        using (collection.BeginBulkOperation())
        {
            Assert.Equal(count, collection.RemoveRange(1, count));
            Assert.Empty(properties);
            Assert.Empty(changes);
        }

        Assert.Equal(count == 1 ? [0, 2, 3, 4] : [0, 3, 4], collection);
        Assert.Equal(["Count", "Item[]"], properties);
        var change = Assert.Single(changes);
        Assert.Equal(expectedAction, change.Action);
        if (count == 1)
        {
            Assert.Equal(1, change.OldStartingIndex);
            Assert.Equal(1, Assert.Single(change.OldItems!));
        }
    }

    [Fact]
    public void IndexedRemovalHonorsDerivedRemovalHooks()
    {
        var collection = new TrackingCollection { 0, 1, 2, 3, 4 };

        Assert.Equal(2, collection.RemoveRange(1, 2));

        Assert.Equal([0, 3, 4], collection);
        Assert.Equal([1, 1], collection.RemovedIndices);
        Assert.Equal(1, collection.Resets);
    }

    [Fact]
    public void IndexedRemovalChecksReentrancyDuringCollectionChanged()
    {
        var collection = new ObservableCollectionEx<int> { 1, 2, 3 };
        collection.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add)
                Assert.Throws<InvalidOperationException>(() => collection.RemoveRange(0, 2));
        };
        collection.CollectionChanged += (_, _) => { };

        collection.Add(4);

        Assert.Equal([1, 2, 3, 4], collection);
    }

    [Fact]
    public void RemoveAllRemovesTheMatchingRowWhenAnEarlierRowIsEqual()
    {
        var first = new RowWithKey(1);
        var matching = new RowWithKey(1) { Value = 2 };
        var collection = new ObservableCollectionEx<RowWithKey> { first, matching };
        var notifications = new List<NotifyCollectionChangedEventArgs>();
        collection.CollectionChanged += (_, args) => notifications.Add(args);

        Assert.Equal(1, collection.RemoveAll(row => row.Value == 2));

        Assert.Same(first, Assert.Single(collection));
        var change = Assert.Single(notifications);
        Assert.Equal(NotifyCollectionChangedAction.Remove, change.Action);
        Assert.Equal(1, change.OldStartingIndex);
        Assert.Same(matching, Assert.Single(change.OldItems!));
    }

    [Fact]
    public void ReplaceAllDoesNotMatchAnEarlierReplacementAgain()
    {
        var collection = new ObservableCollectionEx<int> { 1, 2 };
        var actions = TrackActions(collection);

        Assert.Equal(2, collection.ReplaceAll(_ => true, value => value + 1));

        Assert.Equal([2, 3], collection);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void ReplaceAllStillFindsTheOriginalRowWhenTheCallbackShiftsIt()
    {
        var collection = new ObservableCollectionEx<int> { 0, 1, 2, 3 };

        var count = collection.ReplaceAll(value => value % 2 != 0, value =>
        {
            if (value == 1) collection.RemoveAt(0);
            return value * 10;
        });

        Assert.Equal(2, count);
        Assert.Equal([10, 2, 30], collection);
    }

    [Fact]
    public void UpdateAllReportsTheIndexOfTheMatchingRowWhenAnEarlierRowIsEqual()
    {
        var first = new RowWithKey(1);
        var matching = new RowWithKey(1) { Value = 2 };
        var collection = new ObservableCollectionEx<RowWithKey> { first, matching };
        var notifications = new List<NotifyCollectionChangedEventArgs>();
        collection.CollectionChanged += (_, args) => notifications.Add(args);

        Assert.Equal(1, collection.UpdateAll(row => row.Value == 2, row => row.Value = 3));

        Assert.Equal(0, first.Value);
        Assert.Equal(3, matching.Value);
        var change = Assert.Single(notifications);
        Assert.Equal(NotifyCollectionChangedAction.Replace, change.Action);
        Assert.Equal(1, change.NewStartingIndex);
        Assert.Same(matching, Assert.Single(change.NewItems!));
    }

    [Fact]
    public void FailedUpdateStillNotifiesObserversOfPossibleItemChanges()
    {
        var row = new Row();
        var collection = new ObservableCollectionEx<Row> { row };
        var actions = TrackActions(collection);
        var failure = new InvalidOperationException("test update failure");

        var thrown = Assert.Throws<InvalidOperationException>(() => collection.UpdateAll(_ => true, item =>
        {
            item.Value = 2;
            throw failure;
        }));

        Assert.Same(failure, thrown);
        Assert.Equal(2, row.Value);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
        collection.Add(new Row());
        Assert.Equal([NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Add], actions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SingleAdditionRetainsItsOriginalEventAndIndex(bool insert)
    {
        var collection = new ObservableCollectionEx<int> { 1, 3 };
        var notifications = new List<NotifyCollectionChangedEventArgs>();
        collection.CollectionChanged += (_, args) => notifications.Add(args);

        if (insert)
            collection.InsertRange(1, [2]);
        else
            collection.AddRange([2]);

        var change = Assert.Single(notifications);
        Assert.Equal(NotifyCollectionChangedAction.Add, change.Action);
        Assert.Equal(insert ? 1 : 2, change.NewStartingIndex);
        Assert.Equal(2, Assert.Single(change.NewItems!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RangeInsertionHonorsDerivedInsertionHooks(bool insert)
    {
        var collection = new TrackingCollection { 1, 4 };
        collection.InsertedIndices.Clear();

        if (insert)
            collection.InsertRange(1, [2, 3]);
        else
            collection.AddRange([2, 3]);

        Assert.Equal(insert ? [1, 2, 3, 4] : [1, 4, 2, 3], collection);
        Assert.Equal(insert ? [1, 2] : [2, 3], collection.InsertedIndices);
        Assert.Equal(1, collection.Resets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RangeInsertionChecksReentrancyDuringCollectionChanged(bool insert)
    {
        var collection = new ObservableCollectionEx<int> { 1, 4 };
        Action addRange = insert ? () => collection.InsertRange(1, [2, 3]) : () => collection.AddRange([2, 3]);
        collection.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add)
                Assert.Throws<InvalidOperationException>(addRange);
        };
        collection.CollectionChanged += (_, _) => { };

        collection.Add(5);

        Assert.Equal([1, 4, 5], collection);
    }

    [Fact]
    public void ConsolidatedNotificationGoesThroughTheCollectionOverride()
    {
        var collection = new TrackingCollection();

        collection.AddRange([1, 2]);

        Assert.Equal(1, collection.Resets);
    }

    private static List<NotifyCollectionChangedAction> TrackActions<T>(ObservableCollectionEx<T> collection)
    {
        var actions = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, args) => actions.Add(args.Action);
        return actions;
    }

    private static IEnumerable<int> PartialSource()
    {
        yield return 2;
        throw new InvalidOperationException("test enumeration failure");
    }

    private sealed class Row
    {
        public int Value { get; set; }
    }

    private sealed class RowWithKey(int key) : IEquatable<RowWithKey>
    {
        public int Key { get; } = key;
        public int Value { get; set; }

        public bool Equals(RowWithKey? other) => other?.Key == Key;
        public override bool Equals(object? obj) => Equals(obj as RowWithKey);
        public override int GetHashCode() => Key;
    }

    private sealed class TrackingCollection : ObservableCollectionEx<int>
    {
        public int Resets { get; private set; }
        public int Clears { get; private set; }
        public Action? BeforeClear { get; init; }
        public List<int> InsertedIndices { get; } = [];
        public List<int> RemovedIndices { get; } = [];

        protected override void ClearItems()
        {
            Clears++;
            BeforeClear?.Invoke();
            base.ClearItems();
        }

        protected override void InsertItem(int index, int item)
        {
            InsertedIndices.Add(index);
            base.InsertItem(index, item);
        }

        protected override void RemoveItem(int index)
        {
            RemovedIndices.Add(index);
            base.RemoveItem(index);
        }

        protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs args)
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) Resets++;
            base.OnCollectionChanged(args);
        }
    }
}
