using System.Collections.ObjectModel;
using SnowyRiver.Domain.Shared.Entities;
using SnowyRiver.Domain.Shared.Extensions;

namespace SnowyRiver.Domain.Shared.Tests;

public sealed class CollectionExtensionsTests
{
    public enum Edit
    {
        InsertPrevious,
        InsertNext,
        Remove,
    }

    [Theory]
    [InlineData(Edit.InsertPrevious)]
    [InlineData(Edit.InsertNext)]
    [InlineData(Edit.Remove)]
    public void StaleSelectionLeavesItemsAndTheirSortIdsUnchanged(Edit edit)
    {
        var first = new SortItem { SortId = 3 };
        var last = new SortItem { SortId = 8 };
        Collection<SortItem> items = [first, last];
        var stale = new SortItem { SortId = 4 };

        ApplyEdit(items, stale, edit);

        Assert.Equal(new[] { first, last }, items);
        Assert.Equal(3, first.SortId);
        Assert.Equal(8, last.SortId);
    }

    [Theory]
    [InlineData(Edit.InsertPrevious, 2, 3)]
    [InlineData(Edit.InsertNext, 1, 3)]
    [InlineData(Edit.Remove, 0, 1)]
    public void EditingASelectedItemUpdatesTheOrder(Edit edit, int selectedSortId, int expectedCount)
    {
        var first = new SortItem { SortId = 1 };
        var last = new SortItem { SortId = 2 };
        Collection<SortItem> items = [first, last];

        ApplyEdit(items, first, edit);

        Assert.Equal(Enumerable.Range(1, expectedCount), items.Select(item => item.SortId));
        Assert.Same(last, items[^1]);
        if (selectedSortId == 0)
            Assert.DoesNotContain(first, items);
        else
            Assert.Same(first, items[selectedSortId - 1]);
    }

    private static void ApplyEdit(Collection<SortItem> items, SortItem selected, Edit edit)
    {
        switch (edit)
        {
            case Edit.InsertPrevious:
                items.InsertPreviousAndUpdateSortId(selected);
                break;
            case Edit.InsertNext:
                items.InsertNextAndUpdateSortId(selected);
                break;
            case Edit.Remove:
                items.RemoveAndUpdateSortId(selected);
                break;
        }
    }

    private sealed class SortItem : IHasSortId
    {
        public int SortId { get; set; }
    }
}
