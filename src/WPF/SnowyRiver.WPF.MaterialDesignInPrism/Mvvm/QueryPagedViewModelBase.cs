using SnowyRiver.ComponentModel.NotifyPropertyChanged;
using System.ComponentModel;
using System.Diagnostics;

namespace SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;
public abstract class QueryPagedViewModelBase<TRecord, TRecordFilter>: RegionDialogViewModelBase
    where TRecordFilter : QueryFilter, new()
{
    private long _recordsVersion;
    private CancellationTokenSource? _activeRefresh;
    private (TRecordFilter Filter, int PageIndex)? _pageCorrection;
    private PageNavigation? _pageNavigation;
    private bool _refreshSuspended;

    protected QueryPagedViewModelBase(IRegionManager regionManager)
        : base(regionManager)
    {
        Filter = new TRecordFilter();
    }

    public override void OnNavigatedTo(NavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);
        _refreshSuspended = false;
        _ = HandleRefreshCommandAsync();
    }

    public override void OnNavigatedFrom(NavigationContext navigationContext)
    {
        _refreshSuspended = true;
        InvalidatePendingRefresh();
        base.OnNavigatedFrom(navigationContext);
    }

    protected virtual void FilterOnPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_refreshSuspended || !ReferenceEquals(sender, Filter) || Filter is not { } filter) return;
        if (args.PropertyName == nameof(filter.PageIndex))
        {
            if (_pageCorrection is { } correction
                && ReferenceEquals(correction.Filter, filter) && correction.PageIndex == filter.PageIndex)
                return;

            if (_pageNavigation is { } navigation
                && ReferenceEquals(navigation.Filter, filter) && navigation.TargetPage == filter.PageIndex)
            {
                _pageNavigation = null;
                navigation.RefreshTask = HandleRefreshCommandAsync(navigation);
                return;
            }
        }


        if (args.PropertyName == nameof(filter.PageSize))
        {
            var maximumPage = filter.PageSize > 0 && Records is { TotalCount: > 0 } records
                ? 1 + (records.TotalCount - 1) / filter.PageSize
                : 1;
            if (filter.PageIndex > maximumPage)
            {
                filter.PageIndex = 1;
                return;
            }
        }

        _ = HandleRefreshCommandAsync();
    }

    public DelegateCommand? RefreshCommand
        => field ??= new DelegateCommand(() => _ = HandleRefreshCommandAsync(),
                () => !IsRefreshing)
            .ObservesProperty(() => IsRefreshing);

    public bool IsRefreshing
    {
        get;
        set => SetProperty(ref field, value);
    }

    private async Task HandleRefreshCommandAsync(PageNavigation? navigation = null)
    {
        if (_refreshSuspended) return;

        var filter = Filter;
        var cancellationToken = navigation?.CancellationToken ?? CancellationToken.None;
        using var refresh = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();
        var previous = _activeRefresh;
        _activeRefresh = refresh;
        var readFailed = false;
        try
        {
            CancelRefresh(previous);
            if (ReferenceEquals(_activeRefresh, refresh) && !refresh.IsCancellationRequested)
            {
                IsRefreshing = true;
                if (!refresh.IsCancellationRequested)
                    await RefreshAsync(refresh.Token);
            }
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!refresh.IsCancellationRequested)
            {
                readFailed = true;
                Trace.TraceWarning("Could not refresh the page ({0}).", ex.GetType().Name);
            }
        }
        finally
        {
            if (ReferenceEquals(_activeRefresh, refresh))
            {
                _activeRefresh = null;
                try
                {
                    if ((readFailed || cancellationToken.IsCancellationRequested)
                        && filter is not null && ReferenceEquals(Filter, filter)
                        && (Records?.PageIndex ?? navigation?.PreviousPage) is int displayedPage)
                    {
                        SetPageIndexWithoutRefresh(filter, displayedPage);
                    }
                }
                finally
                {
                    IsRefreshing = _activeRefresh is not null;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private void InvalidatePendingRefresh()
    {
        _recordsVersion++;
        var refresh = _activeRefresh;
        _activeRefresh = null;
        CancelRefresh(refresh);
        IsRefreshing = _activeRefresh is not null;
    }

    private static void CancelRefresh(CancellationTokenSource? refresh)
    {
        try
        {
            refresh?.Cancel();
        }
        catch (AggregateException ex)
        {
            Trace.TraceWarning("Page query cancellation callback failed ({0}).", ex.GetType().Name);
        }
    }

    protected virtual async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var version = ++_recordsVersion;
        var records = await GetRecordsAsync(cancellationToken);
        while (IsCurrentRefresh(version, cancellationToken))
        {
            var lastPage = Math.Max(1, records.TotalPages);
            if (Filter is { } filter && filter.PageIndex > lastPage)
            {
                SetPageIndexWithoutRefresh(filter, lastPage);
                if (!IsCurrentRefresh(version, cancellationToken) || filter.PageIndex != lastPage) return;

                if (records.PageIndex != lastPage)
                {
                    records = await GetRecordsAsync(cancellationToken);
                    continue;
                }
            }

            Records = records;
            return;
        }
    }

    private bool IsCurrentRefresh(long version, CancellationToken cancellationToken)
        => version == _recordsVersion && !cancellationToken.IsCancellationRequested;

    private void SetPageIndexWithoutRefresh(TRecordFilter filter, int pageIndex)
    {
        var previousCorrection = _pageCorrection;
        _pageCorrection = (filter, pageIndex);
        try
        {
            filter.PageIndex = pageIndex;
        }
        finally
        {
            _pageCorrection = previousCorrection;
        }
    }

    protected abstract Task<PagedObservableCollection<TRecord>> GetRecordsAsync(CancellationToken cancellation = default);


    public DelegateCommand? NavigateToFirstPageCommand
        => field ??= CreatePageCommand(() => NavigateToFirstPageAsync(), CanNavigateBackward);

    protected Task NavigateToFirstPageAsync(CancellationToken cancellationToken = default)
        => NavigateToPageAsync(1, cancellationToken);

    public DelegateCommand NavigateToPreviousPageCommand
        => field ??= CreatePageCommand(() => NavigateToPreviousPageAsync(), CanNavigateBackward);

    protected Task NavigateToPreviousPageAsync(CancellationToken cancellationToken = default)
        => Filter is { PageIndex: > 1 } filter
            ? NavigateToPageAsync(filter.PageIndex - 1, cancellationToken)
            : Task.CompletedTask;

    public DelegateCommand? NavigateToNextPageCommand
        => field ??= CreatePageCommand(() => NavigateToNextPageAsync(), CanNavigateForward);

    protected Task NavigateToNextPageAsync(CancellationToken cancellationToken = default)
        => Filter is { PageIndex: > 0 } filter && Records?.TotalPages > filter.PageIndex
            ? NavigateToPageAsync(filter.PageIndex + 1, cancellationToken)
            : Task.CompletedTask;

    public DelegateCommand? NavigateToLastPageCommand
        => field ??= CreatePageCommand(() => NavigateToLastPageAsync(), CanNavigateForward);

    protected Task NavigateToLastPageAsync(CancellationToken cancellationToken = default)
        => Records is { TotalPages: > 0 } records
            ? NavigateToPageAsync(records.TotalPages, cancellationToken)
            : Task.CompletedTask;

    private bool CanNavigateBackward() => !IsRefreshing && Filter?.PageIndex > 1;

    private bool CanNavigateForward()
        => !IsRefreshing && Filter is { PageIndex: > 0 } filter && Records?.TotalPages > filter.PageIndex;

    private DelegateCommand CreatePageCommand(Func<Task> navigate, Func<bool> canNavigate)
    {
        return new DelegateCommand(() =>
            {
                if (canNavigate()) _ = navigate();
            }, canNavigate)
            .ObservesProperty(() => IsRefreshing)
            .ObservesProperty(() => Filter!.PageIndex)
            .ObservesProperty(() => Records!.TotalPages);
    }

    protected virtual Task NavigateToPageAsync(int pageIndex, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Filter is not { } filter) return Task.CompletedTask;

        var lastPage = Records is { } records ? Math.Max(1, records.TotalPages) : int.MaxValue;
        var target = Math.Clamp(pageIndex, 1, lastPage);
        if (target == filter.PageIndex) return Task.CompletedTask;

        var navigation = new PageNavigation(filter, target, cancellationToken);
        var previousNavigation = _pageNavigation;
        _pageNavigation = navigation;
        try
        {
            filter.PageIndex = target;
        }
        finally
        {
            _pageNavigation = previousNavigation;
        }
        return navigation.RefreshTask;
    }

    public DelegateCommand SaveRecordsAsCommand
        => field ??= new DelegateCommand(() => _ = HandleSaveRecordsAsAsync(), CanSaveRecordsAs)
            .ObservesProperty(() => ISavingRecordsAs)
            .ObservesProperty(() => Records!.Count);

    private bool CanSaveRecordsAs() => !ISavingRecordsAs && Records?.Items.Count > 0;

    private async Task HandleSaveRecordsAsAsync()
    {
        if (!CanSaveRecordsAs()) return;

        try
        {
            ISavingRecordsAs = true;
            await SaveRecordsAsAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not export the page ({0}).", ex.GetType().Name);
        }
        finally
        {
            ISavingRecordsAs = false;
        }
    }

    protected virtual async Task SaveRecordsAsAsync(CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
    }

    protected virtual void OnRecordsChanged()
    {
    }

    public bool ISavingRecordsAs
    {
        get;
        set => SetProperty(ref field, value);
    }

    public PagedObservableCollection<TRecord>? Records
    {
        get;
        protected set
        {
            if (SetProperty(ref field, value))
            {
                OnRecordsChanged();
            }
        }
    }

    public TRecordFilter? Filter
    {
        get;
        set
        {
            var oldValue = Filter;
            SetProperty(ref field, value, () =>
            {
                oldValue?.PropertyChanged -= FilterOnPropertyChanged;
                value?.PropertyChanged += FilterOnPropertyChanged;
                InvalidatePendingRefresh();
            });
        }
    }

    private sealed class PageNavigation(TRecordFilter filter, int targetPage, CancellationToken cancellationToken)
    {
        public TRecordFilter Filter { get; } = filter;
        public int PreviousPage { get; } = filter.PageIndex;
        public int TargetPage { get; } = targetPage;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public Task RefreshTask { get; set; } = Task.CompletedTask;
    }
}
