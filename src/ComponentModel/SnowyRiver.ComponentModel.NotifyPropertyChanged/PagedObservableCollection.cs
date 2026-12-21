using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace SnowyRiver.ComponentModel.NotifyPropertyChanged;
public class PagedObservableCollection<T> : NotifyPropertyChangedObject
{
    public PagedObservableCollection()
    {
        Items.CollectionChanged += OnItemsChanged;
    }

    public PagedObservableCollection(IList<T>? source, int? pageIndex, int? pageSize, int totalCount) : this()
    {
        PageIndex = pageIndex ?? 1;
        PageSize = pageSize;
        TotalCount = totalCount;
        if (source is not null)
        {
            Items = new ObservableCollection<T>(source);
        }
    }

    public int? PageIndex
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) UpdateNavigation();
        }
    }

    public int? PageSize
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) UpdateTotalPages();
        }
    }

    public int Count
    {
        get;
        set => SetProperty(ref field, value);
    }

    public int TotalCount
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) UpdateTotalPages();
        }
    }

    public int TotalPages
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) UpdateNavigation();
        }
    }


    public bool HasPreviousPage
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool HasNextPage
    {
        get;
        set => SetProperty(ref field, value);
    }

    public ObservableCollection<T> Items
    {
        get;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (ReferenceEquals(field, value)) return;

            field.CollectionChanged -= OnItemsChanged;
            field = value;
            field.CollectionChanged += OnItemsChanged;
            Count = value.Count;
            RaisePropertyChanged();
        }
    } = [];

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
        => Count = Items.Count;

    private void UpdateTotalPages()
        => TotalPages = PageSize is int size && size > 0 && TotalCount > 0 ? 1 + (TotalCount - 1) / size : 0;

    private void UpdateNavigation()
    {
        HasPreviousPage = TotalPages > 0 && PageIndex > 1;
        HasNextPage = PageIndex > 0 && PageIndex < TotalPages;
    }
}
