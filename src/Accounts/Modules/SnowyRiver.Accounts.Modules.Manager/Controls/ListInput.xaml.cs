using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;

namespace SnowyRiver.Accounts.Modules.Manager.Controls;
/// <summary>
/// LIstSelector.xaml 的交互逻辑
/// </summary>
public partial class ListInput : INotifyPropertyChanged
{
    public ListInput()
    {
        InitializeComponent();
    }

    public static readonly DependencyProperty HeaderHeightProperty = DependencyProperty.Register(
        nameof(HeaderHeight), typeof(double), typeof(ListInput), new PropertyMetadata(double.NaN));

    public double HeaderHeight
    {
        get => (double)GetValue(HeaderHeightProperty);
        set => SetValue(HeaderHeightProperty, value);
    }

    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(string), typeof(ListInput), new PropertyMetadata(default(string)));

    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(ListInput), 
        new PropertyMetadata(null, OnItemsSourceChanged));

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public static readonly DependencyProperty SearchTextProperty = DependencyProperty.Register(
        nameof(SearchText), typeof(string), typeof(ListInput), new PropertyMetadata(null, OnSearchTextChanged));

    private static void OnItemsSourceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var input = (ListInput)sender;
        if (args.OldValue is INotifyCollectionChanged previous)
        {
            CollectionChangedEventManager.RemoveHandler(previous, input.OnSourceCollectionChanged);
        }

        input.UpdateNameSubscriptions(null);
        if (args.NewValue is INotifyCollectionChanged current)
        {
            CollectionChangedEventManager.AddHandler(current, input.OnSourceCollectionChanged);
        }

        input.RefreshSearchResult(forceRefresh: false);
    }

    private static void OnSearchTextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((ListInput)sender).RefreshSearchResult(forceRefresh: false);

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
        => RefreshSearchResult(forceRefresh: false, sourceChanged: true);

    private void OnEntityNameChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => OnEntityNameChanged(sender, args));
            return;
        }

        if (sender is EntityModel entity && _observedNames?.Contains(entity) == true)
            RefreshSearchResult(forceRefresh: false);
    }

    public string? SearchText
    {
        get => (string?)GetValue(SearchTextProperty);
        set => SetValue(SearchTextProperty, value);
    }

    private ObservableCollection<object> _searchResult = new ObservableCollectionEx<object>();
    private HashSet<EntityModel>? _observedNames;

    public ObservableCollection<object> SearchResult
    {
        get => _searchResult;
        set => Set(ref _searchResult, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    public void RefreshSearchResult()
        => RefreshSearchResult(forceRefresh: true, sourceChanged: true);

    private void RefreshSearchResult(bool forceRefresh, bool sourceChanged = false)
    {
        var source = ItemsSource ?? Array.Empty<object>();
        var result = SearchResult;
        if (ReferenceEquals(source, result))
        {
            UpdateNameSubscriptions(null);
            return;
        }

        var searchText = SearchText;
        IEnumerable<object> matches;
        if (string.IsNullOrEmpty(searchText))
        {
            UpdateNameSubscriptions(null);
            matches = source.Cast<object>();
        }
        else
        {
            matches = GetItemsAndTrackNames(source, sourceChanged)
                .Where(entity => entity.Name?.Contains(searchText, StringComparison.CurrentCultureIgnoreCase) == true);
        }

        var snapshot = matches.ToArray();
        if (!forceRefresh && result.SequenceEqual(snapshot, ReferenceEqualityComparer.Instance)) return;

        if (result is ObservableCollectionEx<object> bulkResult)
        {
            bulkResult.Reset(snapshot);
            return;
        }

        result.Clear();
        foreach (var item in snapshot)
        {
            result.Add(item);
        }
    }

    private IEnumerable<EntityModel> GetItemsAndTrackNames(IEnumerable source, bool sourceChanged)
    {
        var entities = source.OfType<EntityModel>();
        if (!sourceChanged && _observedNames is not null && source is INotifyCollectionChanged)
            return entities;

        var snapshot = entities.ToArray();
        UpdateNameSubscriptions(new HashSet<EntityModel>(snapshot, ReferenceEqualityComparer.Instance));
        return snapshot;
    }

    private void UpdateNameSubscriptions(HashSet<EntityModel>? entities)
    {
        if (_observedNames is { } previous)
        {
            foreach (var entity in previous)
            {
                if (entities?.Contains(entity) != true)
                    PropertyChangedEventManager.RemoveHandler(entity, OnEntityNameChanged, nameof(EntityModel.Name));
            }
        }

        if (entities is not null)
        {
            foreach (var entity in entities)
            {
                if (_observedNames?.Contains(entity) != true)
                    PropertyChangedEventManager.AddHandler(entity, OnEntityNameChanged, nameof(EntityModel.Name));
            }
        }

        _observedNames = entities;
    }
}
