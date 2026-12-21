using System.Collections.ObjectModel;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;

namespace SnowyRiver.ComponentModel.Tests;

public sealed class PagedObservableCollectionTests
{
    [Fact]
    public void EmptyPageRetainsQueryMetadata()
    {
        var page = new PagedObservableCollection<int>([], pageIndex: 3, pageSize: 10, totalCount: 25);

        Assert.Empty(page.Items);
        Assert.Equal(0, page.Count);
        Assert.Equal(3, page.PageIndex);
        Assert.Equal(10, page.PageSize);
        Assert.Equal(25, page.TotalCount);
        Assert.Equal(3, page.TotalPages);
        Assert.True(page.HasPreviousPage);
        Assert.False(page.HasNextPage);
    }

    [Fact]
    public void CollectionMutationsUpdateThePageCountAndRaiseNotifications()
    {
        var page = new PagedObservableCollection<int>([1, 2], pageIndex: 1, pageSize: 10, totalCount: 21);
        var counts = new List<int>();
        page.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(page.Count)) counts.Add(page.Count);
        };

        page.Items.Add(3);
        page.Items.Remove(1);
        page.Items.Clear();

        Assert.Equal(new[] { 3, 2, 0 }, counts);
        Assert.Equal(21, page.TotalCount);
        Assert.Equal(3, page.TotalPages);
        Assert.True(page.HasNextPage);
    }

    [Fact]
    public void ReplacingItemsStopsObservingTheOldCollection()
    {
        var page = new PagedObservableCollection<int>();
        var original = page.Items;
        page.Items = new ObservableCollection<int>([1, 2]);

        Assert.Equal(2, page.Count);
        page.Items.Add(3);
        original.Add(4);

        Assert.Equal(3, page.Count);
    }

    [Fact]
    public void ChangingPaginationInputsUpdatesPageCountAndNavigationFlags()
    {
        var page = new PagedObservableCollection<int>([1], pageIndex: 1, pageSize: 10, totalCount: 21);

        Assert.False(page.HasPreviousPage);
        Assert.True(page.HasNextPage);
        page.PageIndex = 3;
        Assert.True(page.HasPreviousPage);
        Assert.False(page.HasNextPage);

        Assert.PropertyChanged(page, nameof(page.TotalPages), () => page.PageSize = 5);
        Assert.Equal(5, page.TotalPages);
        Assert.True(page.HasNextPage);

        page.TotalCount = 0;
        Assert.Equal(0, page.TotalPages);
        Assert.False(page.HasPreviousPage);
        Assert.False(page.HasNextPage);
    }
}
