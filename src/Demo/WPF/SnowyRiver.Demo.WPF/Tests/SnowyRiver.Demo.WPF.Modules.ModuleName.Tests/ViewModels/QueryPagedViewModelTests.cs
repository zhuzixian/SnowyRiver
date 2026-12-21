#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Prism.Navigation.Regions;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;
using Xunit;

namespace SnowyRiver.Demo.WPF.ViewModels;

public sealed class QueryPagedViewModelTests
{
    [Fact]
    public void EmptyResultsCannotNavigateToPageZero()
    {
        var viewModel = new TestViewModel();
        viewModel.Show(new PagedObservableCollection<int>([], 1, 16, 0));

        var nextPage = viewModel.NavigateToNextPageCommand;
        var lastPage = viewModel.NavigateToLastPageCommand;
        Assert.NotNull(nextPage);
        Assert.NotNull(lastPage);
        Assert.False(nextPage.CanExecute());
        Assert.False(lastPage.CanExecute());
        nextPage.Execute();
        lastPage.Execute();

        Assert.Equal(1, viewModel.Filter!.PageIndex);
        Assert.Equal(0, viewModel.Queries);
    }

    [Fact]
    public async Task AStalePageIsReplacedByTheLastAvailablePage()
    {
        var token = TestContext.Current.CancellationToken;
        var original = new PagedObservableCollection<int>([33], 3, 16, 48);
        var missing = new PagedObservableCollection<int>([], 3, 16, 24);
        var last = new PagedObservableCollection<int>([17], 2, 16, 24);
        var lastRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastRead = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<int>();
        var viewModel = new TestViewModel
        {
            Query = (pageIndex, cancellationToken) =>
            {
                requests.Add(pageIndex);
                if (pageIndex == 3) return Task.FromResult(missing);

                lastRequested.TrySetResult();
                return lastRead.Task.WaitAsync(cancellationToken);
            }
        };
        viewModel.Show(original);

        viewModel.Filter!.PageIndex = 3;
        try
        {
            Assert.Equal(2, viewModel.Filter.PageIndex);
            await lastRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Same(original, viewModel.Records);
            Assert.True(viewModel.IsRefreshing);
        }
        finally
        {
            lastRead.TrySetResult(last);
            await WaitForIdleAsync(viewModel, token);
        }

        Assert.Equal([3, 2], requests);
        Assert.Same(last, viewModel.Records);
    }

    [Fact]
    public void AnEmptyDataSetReturnsToPageOne()
    {
        var requests = new List<int>();
        var viewModel = new TestViewModel
        {
            Query = (pageIndex, _) =>
            {
                requests.Add(pageIndex);
                return Task.FromResult(new PagedObservableCollection<int>([], pageIndex, 16, 0));
            }
        };

        viewModel.Filter!.PageIndex = 3;

        Assert.Equal([3, 1], requests);
        Assert.Equal(1, viewModel.Filter.PageIndex);
        Assert.Equal(1, viewModel.Records?.PageIndex);
        Assert.False(viewModel.NavigateToPreviousPageCommand.CanExecute());
    }

    [Fact]
    public void APageAlreadyCorrectedByTheQueryIsPublishedWithoutAnotherRead()
    {
        var last = new PagedObservableCollection<int>([17], 2, 16, 24);
        var viewModel = new TestViewModel { Query = (_, _) => Task.FromResult(last) };

        viewModel.Filter!.PageIndex = 3;

        Assert.Equal(2, viewModel.Filter.PageIndex);
        Assert.Equal(1, viewModel.Queries);
        Assert.Same(last, viewModel.Records);
    }

    [Fact]
    public void ChangingPageSizeOnAnEmptyFirstPageStillRefreshes()
    {
        var viewModel = new TestViewModel();
        viewModel.Show(new PagedObservableCollection<int>([], 1, 16, 0));

        viewModel.Filter!.PageSize = 8;

        Assert.Equal(1, viewModel.Queries);
        Assert.Equal(8, viewModel.Records?.PageSize);
    }

    [Fact]
    public void ExportAvailabilityFollowsTheCurrentPageItems()
    {
        var viewModel = new TestViewModel();
        var records = new PagedObservableCollection<int>([], 1, 16, 0);
        viewModel.Show(records);
        var canExecuteChanged = 0;
        viewModel.SaveRecordsAsCommand.CanExecuteChanged += (_, _) => canExecuteChanged++;

        Assert.False(viewModel.SaveRecordsAsCommand.CanExecute());
        records.Items.Add(1);
        Assert.True(viewModel.SaveRecordsAsCommand.CanExecute());
        records.Items.Clear();
        Assert.False(viewModel.SaveRecordsAsCommand.CanExecute());
        Assert.Equal(2, canExecuteChanged);
    }

    [Fact]
    public void ExecutingTheExportCommandOnAnEmptyPageDoesNotStartAWrite()
    {
        var writes = 0;
        var viewModel = new TestViewModel
        {
            Export = () =>
            {
                writes++;
                return Task.CompletedTask;
            }
        };
        var command = viewModel.SaveRecordsAsCommand;

        command.Execute();
        viewModel.Show(new PagedObservableCollection<int>([], 1, 16, 0));
        command.Execute();

        Assert.Equal(0, writes);
        Assert.False(viewModel.ISavingRecordsAs);
        Assert.False(command.CanExecute());
    }

    [Fact]
    public async Task ExportPreventsOverlappingWritesAndCanRetryAfterFailure()
    {
        var token = TestContext.Current.CancellationToken;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var viewModel = new TestViewModel { Export = () => ++writes == 1 ? first.Task : Task.CompletedTask };
        viewModel.Show(new PagedObservableCollection<int>([1], 1, 16, 1));
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.ISavingRecordsAs) && !viewModel.ISavingRecordsAs)
                idle.TrySetResult();
        };
        var command = viewModel.SaveRecordsAsCommand;

        try
        {
            command.Execute();
            Assert.True(viewModel.ISavingRecordsAs);
            Assert.False(command.CanExecute());

            command.Execute();
            Assert.Equal(1, writes);
            Assert.True(viewModel.ISavingRecordsAs);

            first.SetException(new InvalidOperationException("Test export failure."));
            await idle.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.True(command.CanExecute());
            command.Execute();
            Assert.Equal(2, writes);
            Assert.False(viewModel.ISavingRecordsAs);
        }
        finally
        {
            first.TrySetResult();
        }
    }

    [Fact]
    public void PageCommandsFollowTheCurrentBounds()
    {
        var viewModel = new TestViewModel
        {
            Query = (pageIndex, _) => Task.FromResult(new PagedObservableCollection<int>([pageIndex], pageIndex, 16, 32)),
        };
        viewModel.Show(new PagedObservableCollection<int>([1], 1, 16, 32));
        var canExecuteChanged = 0;
        var nextPage = viewModel.NavigateToNextPageCommand;
        Assert.NotNull(nextPage);
        nextPage.CanExecuteChanged += (_, _) => canExecuteChanged++;

        Assert.True(nextPage.CanExecute());
        Assert.False(viewModel.NavigateToPreviousPageCommand.CanExecute());
        nextPage.Execute();
        Assert.Equal(2, viewModel.Filter!.PageIndex);
        Assert.False(nextPage.CanExecute());
        Assert.True(viewModel.NavigateToPreviousPageCommand.CanExecute());

        canExecuteChanged = 0;
        viewModel.Records!.TotalCount = 48;
        Assert.True(nextPage.CanExecute());
        Assert.Equal(1, canExecuteChanged);
    }

    [Fact]
    public async Task AnOlderFilterQueryCannotOverwriteTheLatestPage()
    {
        var token = TestContext.Current.CancellationToken;
        var older = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderPage = new PagedObservableCollection<int>([], 2, 16, 16);
        var newerPage = new PagedObservableCollection<int>([3], 3, 16, 48);
        var viewModel = new TestViewModel { Query = (pageIndex, _) => pageIndex == 2 ? older.Task : newer.Task };
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.Records) && ReferenceEquals(viewModel.Records, newerPage))
                published.TrySetResult();
            if (args.PropertyName == nameof(viewModel.IsRefreshing) && !viewModel.IsRefreshing)
                idle.TrySetResult();
        };

        var earlier = viewModel.GoToPageAsync(2, token);
        viewModel.Filter!.PageIndex = 3;
        newer.SetResult(newerPage);
        try
        {
            await published.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            older.SetResult(olderPage);
            await earlier.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        await idle.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Same(newerPage, viewModel.Records);
        Assert.Equal(3, viewModel.Filter.PageIndex);
    }

    [Fact]
    public async Task AnObsoleteReadDoesNotKeepTheReadyPageBusyOrClearTheNextRead()
    {
        var token = TestContext.Current.CancellationToken;
        var olderRead = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latestRead = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new PagedObservableCollection<int>([17], 2, 16, 64);
        var third = new PagedObservableCollection<int>([33], 3, 16, 64);
        var fourth = new PagedObservableCollection<int>([49], 4, 16, 64);
        var viewModel = new TestViewModel
        {
            Query = (pageIndex, _) => pageIndex switch
            {
                2 => olderRead.Task,
                3 => Task.FromResult(third),
                4 => latestRead.Task,
                _ => throw new InvalidOperationException("Unexpected page.")
            }
        };
        viewModel.Show(new PagedObservableCollection<int>([1], 1, 16, 64));

        var earlier = viewModel.GoToPageAsync(2, token);
        Task? latest = null;
        try
        {
            await viewModel.GoToPageAsync(3, token).WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.False(earlier.IsCompleted);
            Assert.Same(third, viewModel.Records);
            Assert.False(viewModel.IsRefreshing);
            Assert.True(viewModel.NavigateToNextPageCommand!.CanExecute());

            latest = viewModel.GoToPageAsync(4, token);
            olderRead.SetResult(second);
            await earlier.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.True(viewModel.IsRefreshing);
            Assert.Same(third, viewModel.Records);
        }
        finally
        {
            olderRead.TrySetResult(second);
            latestRead.TrySetResult(fourth);
            await earlier.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (latest is not null) await latest.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.False(viewModel.IsRefreshing);
        Assert.Same(fourth, viewModel.Records);
    }

    [Fact]
    public async Task ChangingThePageCancelsTheEarlierQuery()
    {
        var token = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderPage = new PagedObservableCollection<int>([2], 2, 16, 48);
        var newerPage = new PagedObservableCollection<int>([3], 3, 16, 48);
        var viewModel = new TestViewModel
        {
            Query = (pageIndex, queryToken) =>
            {
                if (pageIndex != 2) return Task.FromResult(newerPage);

                started.TrySetResult(queryToken);
                return older.Task.WaitAsync(queryToken);
            }
        };

        var earlier = viewModel.GoToPageAsync(2, token);
        try
        {
            var olderToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            viewModel.Filter!.PageIndex = 3;

            Assert.True(olderToken.IsCancellationRequested);
            await WaitForIdleAsync(viewModel, token);
            Assert.Same(newerPage, viewModel.Records);
        }
        finally
        {
            older.TrySetResult(olderPage);
            await earlier.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
    }

    [Fact]
    public async Task ProgrammaticNavigationWaitsForThePageRead()
    {
        var token = TestContext.Current.CancellationToken;
        var read = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextPage = new PagedObservableCollection<int>([17], 2, 16, 32);
        var viewModel = new TestViewModel { Query = (_, cancellationToken) => read.Task.WaitAsync(cancellationToken) };
        viewModel.Show(new PagedObservableCollection<int>([1], 1, 16, 32));

        var navigation = viewModel.GoToPageAsync(2, token);
        try
        {
            Assert.False(navigation.IsCompleted);
            Assert.True(viewModel.IsRefreshing);
        }
        finally
        {
            read.TrySetResult(nextPage);
            await WaitForIdleAsync(viewModel, token);
        }

        await navigation.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Same(nextPage, viewModel.Records);
        Assert.Equal(1, viewModel.Queries);
    }

    [Fact]
    public async Task CancelingProgrammaticNavigationRestoresTheDisplayedPage()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var original = new PagedObservableCollection<int>([1], 1, 16, 32);
        var nextPage = new PagedObservableCollection<int>([17], 2, 16, 32);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new TestViewModel
        {
            Query = (_, queryToken) =>
            {
                started.TrySetResult(queryToken);
                return read.Task.WaitAsync(queryToken);
            }
        };
        viewModel.Show(original);

        var navigation = viewModel.GoToPageAsync(2, cancellation.Token);
        try
        {
            var queryToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await cancellation.CancelAsync();

            Assert.True(queryToken.IsCancellationRequested);
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => navigation.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.Equal(1, viewModel.Filter!.PageIndex);
            Assert.Same(original, viewModel.Records);
            Assert.False(viewModel.IsRefreshing);
            Assert.Equal(1, viewModel.Queries);
        }
        finally
        {
            read.TrySetResult(nextPage);
            await WaitForIdleAsync(viewModel, token);
        }
    }

    [Fact]
    public async Task CancelingAnEarlierNavigationDoesNotRestoreItsPreviousPageOverANewerOne()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var older = new PagedObservableCollection<int>([17], 2, 16, 48);
        var current = new PagedObservableCollection<int>([33], 3, 16, 48);
        var oldRead = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new TestViewModel
        {
            Query = (pageIndex, _) => pageIndex == 2 ? oldRead.Task : Task.FromResult(current)
        };
        viewModel.Show(new PagedObservableCollection<int>([1], 1, 16, 48));

        var earlier = viewModel.GoToPageAsync(2, cancellation.Token);
        try
        {
            await viewModel.GoToPageAsync(3, token).WaitAsync(TimeSpan.FromSeconds(5), token);
            await cancellation.CancelAsync();
            oldRead.TrySetResult(older);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => earlier.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(3, viewModel.Filter!.PageIndex);
            Assert.Same(current, viewModel.Records);
            Assert.Equal(2, viewModel.Queries);
        }
        finally
        {
            oldRead.TrySetResult(older);
            await WaitForIdleAsync(viewModel, token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPageReadsRestoreTheDisplayedPageAndCanBeRetried(bool programmatic)
    {
        var token = TestContext.Current.CancellationToken;
        var original = new PagedObservableCollection<int>([1], 1, 16, 32);
        var nextPage = new PagedObservableCollection<int>([17], 2, 16, 32);
        var reads = 0;
        var viewModel = new TestViewModel
        {
            Query = (_, _) => ++reads == 1
                ? Task.FromException<PagedObservableCollection<int>>(new InvalidOperationException("Test read failure."))
                : Task.FromResult(nextPage)
        };
        viewModel.Show(original);

        if (programmatic)
            await viewModel.GoToPageAsync(2, token);
        else
            viewModel.Filter!.PageIndex = 2;

        Assert.Same(original, viewModel.Records);
        Assert.Equal(1, viewModel.Filter!.PageIndex);
        Assert.True(viewModel.NavigateToNextPageCommand!.CanExecute());
        Assert.Equal(1, reads);

        await viewModel.GoToPageAsync(2, token);

        Assert.Same(nextPage, viewModel.Records);
        Assert.Equal(2, viewModel.Filter.PageIndex);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void FailureWhileReadingACorrectedPageRestoresTheDisplayedPage()
    {
        var original = new PagedObservableCollection<int>([33], 3, 16, 48);
        var missing = new PagedObservableCollection<int>([], 3, 16, 24);
        var last = new PagedObservableCollection<int>([17], 2, 16, 24);
        var requests = new List<int>();
        var viewModel = new TestViewModel
        {
            Filter = new QueryFilter { PageIndex = 3 },
            Query = (pageIndex, _) =>
            {
                requests.Add(pageIndex);
                if (pageIndex == 3) return Task.FromResult(missing);
                return requests.Count == 2
                    ? Task.FromException<PagedObservableCollection<int>>(new InvalidOperationException("Test read failure."))
                    : Task.FromResult(last);
            }
        };
        viewModel.Show(original);

        viewModel.RefreshCommand!.Execute();

        Assert.Same(original, viewModel.Records);
        Assert.Equal(3, viewModel.Filter!.PageIndex);
        Assert.Equal([3, 2], requests);

        viewModel.RefreshCommand.Execute();

        Assert.Same(last, viewModel.Records);
        Assert.Equal(2, viewModel.Filter.PageIndex);
        Assert.Equal([3, 2, 3, 2], requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavingThePageCancelsTheReadAndDiscardsItsLateResult(bool reenter)
    {
        var token = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var savedPage = new PagedObservableCollection<int>([1], 1, 16, 32);
        var olderPage = new PagedObservableCollection<int>([2], 2, 16, 32);
        var newerPage = new PagedObservableCollection<int>([3], 2, 16, 32);
        var navigation = new NavigationContext(null!, new Uri("List", UriKind.Relative));
        var viewModel = new TestViewModel
        {
            Query = (_, queryToken) => started.TrySetResult(queryToken) ? older.Task : Task.FromResult(newerPage)
        };
        viewModel.Show(savedPage);

        var earlier = viewModel.GoToPageAsync(2, token);
        try
        {
            var olderToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            viewModel.OnNavigatedFrom(navigation);

            Assert.True(olderToken.IsCancellationRequested);
            Assert.False(viewModel.IsRefreshing);
            if (reenter)
            {
                viewModel.OnNavigatedTo(navigation);
                Assert.Same(newerPage, viewModel.Records);
            }
        }
        finally
        {
            older.TrySetResult(olderPage);
            await earlier.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.Same(reenter ? newerPage : savedPage, viewModel.Records);
    }

    [Fact]
    public void LeavingThePageDefersFilterChangesUntilTheNextNavigation()
    {
        var requests = new List<int>();
        var viewModel = new TestViewModel
        {
            Query = (page, _) =>
            {
                requests.Add(page);
                return Task.FromResult(new PagedObservableCollection<int>([page], page, 16, 64));
            }
        };
        var navigation = new NavigationContext(null!, new Uri("List", UriKind.Relative));
        viewModel.OnNavigatedTo(navigation);
        var displayed = viewModel.Records;

        viewModel.OnNavigatedFrom(navigation);
        viewModel.Filter!.PageIndex = 2;
        viewModel.Filter = new QueryFilter { PageIndex = 3 };
        viewModel.Filter.StartTime = DateTime.Today.AddDays(-1);
        viewModel.RefreshCommand!.Execute();
        Assert.Equal([1], requests);
        Assert.Same(displayed, viewModel.Records);

        viewModel.OnNavigatedTo(navigation);
        Assert.Equal([1, 3], requests);
        Assert.Equal(3, Assert.Single(viewModel.Records!.Items));
    }

    [Fact]
    public async Task ReplacingTheFilterCancelsItsPendingRead()
    {
        var token = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = new TaskCompletionSource<PagedObservableCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new TestViewModel
        {
            Query = (_, queryToken) =>
            {
                started.TrySetResult(queryToken);
                return older.Task.WaitAsync(queryToken);
            }
        };

        var earlier = viewModel.GoToPageAsync(2, token);
        try
        {
            var olderToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            viewModel.Filter = new QueryFilter();

            Assert.True(olderToken.IsCancellationRequested);
            await WaitForIdleAsync(viewModel, token);
        }
        finally
        {
            older.TrySetResult(new PagedObservableCollection<int>([2], 2, 16, 32));
            await earlier.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        Assert.Null(viewModel.Records);
    }

    private static async Task WaitForIdleAsync(TestViewModel viewModel, CancellationToken cancellationToken)
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(viewModel.IsRefreshing) && !viewModel.IsRefreshing)
                idle.TrySetResult();
        }

        viewModel.PropertyChanged += OnPropertyChanged;
        try
        {
            if (viewModel.IsRefreshing) await idle.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        finally
        {
            viewModel.PropertyChanged -= OnPropertyChanged;
        }
    }

    private sealed class TestViewModel : QueryPagedViewModelBase<int, QueryFilter>
    {
        public TestViewModel() : base(new RegionManager())
        {
        }

        public int Queries { get; private set; }
        public Func<int, CancellationToken, Task<PagedObservableCollection<int>>>? Query { get; init; }
        public Func<Task>? Export { get; init; }

        public void Show(PagedObservableCollection<int> records) => Records = records;

        public Task GoToPageAsync(int pageIndex, CancellationToken cancellationToken)
            => NavigateToPageAsync(pageIndex, cancellationToken);

        protected override Task SaveRecordsAsAsync(CancellationToken cancellationToken = default)
            => Export?.Invoke() ?? Task.CompletedTask;

        protected override Task<PagedObservableCollection<int>> GetRecordsAsync(CancellationToken cancellation = default)
        {
            Queries++;
            return Query?.Invoke(Filter!.PageIndex, cancellation)
                ?? Task.FromResult(new PagedObservableCollection<int>([], Filter!.PageIndex, Filter.PageSize, 0));
        }
    }
}
