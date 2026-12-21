using System.ComponentModel;
using System.Data.Common;
using MapsterMapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Prism.Commands;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.EntityFramework;
using SnowyRiver.Accounts.Modules.Manager;
using SnowyRiver.Accounts.Modules.Manager.Properties;
using SnowyRiver.Accounts.Modules.Manager.ViewModels;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.EF.DataAccess.Abstractions;
using SnowyRiver.EF.DataAccess.Extensions;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;
using TeamEntity = SnowyRiver.Accounts.Domain.Entities.Team;

namespace SnowyRiver.Accounts.Tests;

public sealed class ManagerListTests : IAsyncLifetime
{
    private readonly Guid _firstTeamId = Guid.NewGuid();
    private readonly Guid _secondTeamId = Guid.NewGuid();
    private readonly ListCommandInterceptor _interceptor = new();
    private readonly SqliteConnection _anchor;
    private readonly ServiceProvider _services;

    public ManagerListTests()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"manager-list-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString();
        _anchor = new SqliteConnection(connectionString);
        var services = new ServiceCollection();
        services.AddDbContext<AccountsDbContext>(options =>
            options.UseSqlite(connectionString).AddInterceptors(_interceptor));
        services.AddScoped<DbContext, AccountsDbContext>();
        services.AddUnitOfWorkFactory();
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        await _anchor.OpenAsync(token);
        await using var scope = _services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        await database.Database.EnsureCreatedAsync(token);
        database.AddRange(new TeamEntity { Id = _firstTeamId, Name = "first team" },
            new TeamEntity { Id = _secondTeamId, Name = "second team" });
        await database.SaveChangesAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _anchor.DisposeAsync();
    }

    [Fact]
    public async Task RefreshDisablesCompetingCommandsWhileTheReadIsPending()
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var originalModels = manager.Models;
        Assert.False(manager.IsRefreshing);
        Assert.False(manager.HasLoadedList);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _interceptor.BeforeRead = _ =>
        {
            reads++;
            started.TrySetResult();
            return release.Task;
        };

        var refresh = RunCommandAsync(manager, manager.RefreshCommand, token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.True(manager.IsRefreshing);
            Assert.False(manager.HasLoadedList);
            Assert.Same(originalModels, manager.Models);
            Assert.False(manager.RefreshCommand.CanExecute());
            Assert.False(manager.DeleteCommand.CanExecute());
            Assert.False(manager.UpdateCommand.CanExecute());
            Assert.False(manager.CreateCommand.CanExecute());

            manager.RefreshCommand.Execute();
            manager.OnNavigatedTo(new NavigationContext(null!, new Uri("Teams", UriKind.Relative)));
            manager.OnNavigatedTo(new NavigationContext(null!, new Uri("Teams", UriKind.Relative)));
            Assert.Equal(1, reads);
        }
        finally
        {
            release.TrySetResult();
            await refresh;
        }

        Assert.Equal(2, reads);
        Assert.False(manager.IsRefreshing);
        Assert.True(manager.HasLoadedList);
        Assert.True(manager.RefreshCommand.CanExecute());
    }

    [Fact]
    public async Task AnEmptySuccessfulReadMarksTheListAsLoaded()
    {
        var token = TestContext.Current.CancellationToken;
        await using (var scope = _services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            await database.Set<TeamEntity>().ExecuteDeleteAsync(token);
        }

        var manager = CreateManager();
        manager.Models.Clear();
        manager.SelectedModel = null;
        _interceptor.BeforeRead = _ => Task.FromException(new InvalidOperationException("Test first query failure."));

        await RunCommandAsync(manager, manager.RefreshCommand, token);

        Assert.False(manager.HasLoadedList);
        Assert.False(manager.IsRefreshing);
        Assert.NotEmpty(manager.ListMessage);

        _interceptor.BeforeRead = null;
        await RunCommandAsync(manager, manager.RefreshCommand, token);

        Assert.True(manager.HasLoadedList);
        Assert.False(manager.IsRefreshing);
        Assert.Empty(manager.Models);
        Assert.Empty(manager.ListMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditorNavigationBlocksRepeatsAndReportsFailure(bool create)
    {
        var token = TestContext.Current.CancellationToken;
        var region = new Region { Name = RegionNames.TeamsManagerViewRegion };
        var navigation = new PendingEditorNavigation(region);
        region.NavigationService = navigation;
        var regions = new RegionManager();
        regions.Regions.Add(region);
        var manager = CreateManager(regions);
        var selected = manager.SelectedModel;
        var command = create ? manager.CreateCommand : manager.UpdateCommand;

        var opening = RunCommandAsync(manager, command, token);
        try
        {
            var request = Assert.IsType<NavigationContext>(navigation.LastRequest);
            Assert.Equal(ViewNames.TeamEditorView, request.Uri.OriginalString);
            var draft = Assert.IsType<Team>(request.Parameters.GetValue<Team>("Model"));
            Assert.Equal(create ? Guid.Empty : _firstTeamId, draft.Id);
            Assert.NotSame(selected, draft);
            Assert.False(manager.CreateCommand.CanExecute());
            Assert.False(manager.UpdateCommand.CanExecute());
            Assert.False(manager.RefreshCommand.CanExecute());
            Assert.False(manager.DeleteCommand.CanExecute());

            manager.CreateCommand.Execute();
            manager.UpdateCommand.Execute();
            Assert.Equal(1, navigation.Requests);
        }
        finally
        {
            navigation.Complete(create ? new NavigationResult(false) : new NavigationResult(new InvalidOperationException("test navigation failure")));
            await opening;
        }

        Assert.Equal(Resources.ResourceManager.GetString("ManagerEditFailed"), manager.ListMessage);
        Assert.Same(selected, manager.SelectedModel);
        Assert.True(command.CanExecute());

        var retry = RunCommandAsync(manager, command, token);
        navigation.Complete(new NavigationResult(true));
        await retry;

        Assert.Equal(2, navigation.Requests);
        Assert.Empty(manager.ListMessage);
        Assert.True(command.CanExecute());
    }

    [Fact]
    public async Task RefreshRebindsTheSelectedRecordToTheNewList()
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var original = manager.SelectedModel;

        await RunCommandAsync(manager, manager.RefreshCommand, token);

        var selected = manager.Models.Single(model => model.Id == _firstTeamId);
        Assert.NotSame(original, selected);
        Assert.Same(selected, manager.SelectedModel);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LeavingThePageDiscardsPendingResultsAndQueuedRefreshes(bool failRead, bool requestAnotherRead)
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var originalModels = manager.Models;
        var originalSelection = manager.SelectedModel;
        var navigation = new NavigationContext(null!, new Uri("Teams", UriKind.Relative));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _interceptor.BeforeRead = async _ =>
        {
            if (++reads != 1) return;

            started.TrySetResult();
            await release.Task;
            if (failRead) throw new InvalidOperationException("Test abandoned query failure.");
        };

        var refresh = RunCommandAsync(manager, manager.RefreshCommand, token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (requestAnotherRead) manager.OnNavigatedTo(navigation);
            manager.OnNavigatedFrom(navigation);
        }
        finally
        {
            release.TrySetResult();
            await refresh;
        }

        Assert.Equal(1, reads);
        Assert.Same(originalModels, manager.Models);
        Assert.Same(originalSelection, manager.SelectedModel);
        Assert.Empty(manager.ListMessage);
        Assert.False(manager.IsRefreshing);
        Assert.False(manager.HasLoadedList);

        await RunListActionAsync(manager, () => manager.OnNavigatedTo(navigation), token);

        Assert.Equal(2, reads);
        Assert.True(manager.HasLoadedList);
        Assert.NotSame(originalModels, manager.Models);
        Assert.Same(manager.Models.Single(model => model.Id == _firstTeamId), manager.SelectedModel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavingThePageCancelsTheDatabaseRead(bool? teamsEnabled)
    {
        var token = TestContext.Current.CancellationToken;
        RegionViewModelBase manager;
        Func<bool> isBusy;
        if (teamsEnabled is bool enabled)
        {
            var users = new UsersManagerViewModel(_services.GetRequiredService<IUnitOfWorkFactory>(),
                new Mapper(), null!, new RegionManager()) { TeamsEnable = enabled };
            manager = users;
            isBusy = () => users.IsBusy;
        }
        else
        {
            var teams = CreateManager();
            manager = teams;
            isBusy = () => teams.IsBusy;
        }

        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _interceptor.BeforeRead = cancellationToken =>
        {
            started.TrySetResult(cancellationToken);
            return release.Task.WaitAsync(cancellationToken);
        };

        var navigation = new NavigationContext(null!, new Uri("Manager", UriKind.Relative));
        var refresh = RunListActionAsync(manager, isBusy, () => manager.OnNavigatedTo(navigation), token);
        try
        {
            var queryToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            manager.OnNavigatedFrom(navigation);

            Assert.True(queryToken.IsCancellationRequested);
            await refresh.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.False(isBusy());
        }
        finally
        {
            release.TrySetResult();
            await refresh;
        }
    }

    [Fact]
    public async Task ANewVisitCancelsTheSupersededReadAndLoadsTheList()
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _interceptor.BeforeRead = cancellationToken =>
        {
            if (++reads != 1) return Task.CompletedTask;

            started.TrySetResult(cancellationToken);
            return release.Task.WaitAsync(cancellationToken);
        };

        var refresh = RunCommandAsync(manager, manager.RefreshCommand, token);
        try
        {
            var queryToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            manager.OnNavigatedTo(new NavigationContext(null!, new Uri("Teams", UriKind.Relative)));

            Assert.True(queryToken.IsCancellationRequested);
            await refresh.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(2, reads);
            Assert.True(manager.HasLoadedList);
            Assert.Empty(manager.ListMessage);
            Assert.Same(manager.Models.Single(model => model.Id == _firstTeamId), manager.SelectedModel);
        }
        finally
        {
            release.TrySetResult();
            await refresh;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersededRefreshLeavesTheListAndMessageAloneUntilTheNewReadCompletes(bool failPreviousRead)
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var originalModels = manager.Models;
        var originalSelection = manager.SelectedModel;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _interceptor.BeforeRead = async cancellationToken =>
        {
            if (++reads == 1)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task;
                if (failPreviousRead) throw new InvalidOperationException("Test superseded query failure.");
            }
            else
            {
                secondStarted.TrySetResult();
                await releaseSecond.Task.WaitAsync(cancellationToken);
            }
        };

        var refresh = RunCommandAsync(manager, manager.RefreshCommand, token);
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            manager.OnNavigatedTo(new NavigationContext(null!, new Uri("Teams", UriKind.Relative)));
            releaseFirst.TrySetResult();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.True(manager.IsBusy);
            Assert.True(manager.IsRefreshing);
            Assert.False(manager.HasLoadedList);
            Assert.Same(originalModels, manager.Models);
            Assert.Same(originalSelection, manager.SelectedModel);
            Assert.Empty(manager.ListMessage);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            await refresh;
        }

        Assert.Equal(2, reads);
        Assert.False(manager.IsRefreshing);
        Assert.True(manager.HasLoadedList);
        Assert.NotSame(originalModels, manager.Models);
        Assert.Same(manager.Models.Single(model => model.Id == _firstTeamId), manager.SelectedModel);
        Assert.Empty(manager.ListMessage);
    }

    [Fact]
    public async Task RefreshFailureLeavesTheLastSuccessfulListInPlace()
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var models = manager.Models;
        var selected = manager.SelectedModel;
        _interceptor.BeforeRead = _ => Task.FromException(new InvalidOperationException("test query failure"));

        await RunCommandAsync(manager, manager.RefreshCommand, token);

        Assert.Same(models, manager.Models);
        Assert.Same(selected, manager.SelectedModel);
        Assert.Equal(Resources.ResourceManager.GetString("ManagerRefreshFailed"), manager.ListMessage);
        Assert.True(manager.RefreshCommand.CanExecute());

        _interceptor.BeforeRead = null;
        await RunCommandAsync(manager, manager.RefreshCommand, token);

        Assert.NotSame(models, manager.Models);
        Assert.Empty(manager.ListMessage);
    }

    [Fact]
    public async Task DeleteFailureKeepsTheRecordSelected()
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var selected = manager.SelectedModel;
        _interceptor.BeforeDelete = _ => Task.FromException(new InvalidOperationException("test delete failure"));

        await RunCommandAsync(manager, manager.DeleteCommand, token);

        Assert.Equal(2, manager.Models.Count);
        Assert.Same(selected, manager.SelectedModel);
        Assert.Equal(Resources.ResourceManager.GetString("ManagerDeleteFailed"), manager.ListMessage);
        Assert.True(manager.DeleteCommand.CanExecute());
    }

    [Fact]
    public async Task CompletedDeleteStaysRemovedIfReloadFailsAndASecondDeleteIsIgnored()
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var second = manager.Models.Single(model => model.Id == _secondTeamId);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        _interceptor.BeforeDelete = cancellationToken =>
        {
            writes++;
            started.TrySetResult();
            return release.Task.WaitAsync(cancellationToken);
        };
        _interceptor.BeforeRead = _ => Task.FromException(new InvalidOperationException("test reload failure"));

        var deleting = RunCommandAsync(manager, manager.DeleteCommand, token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            manager.SelectedModel = second;
            Assert.False(manager.DeleteCommand.CanExecute());
            manager.DeleteCommand.Execute();
            Assert.Equal(1, writes);
        }
        finally
        {
            release.TrySetResult();
            await deleting;
        }

        Assert.Same(second, Assert.Single(manager.Models));
        Assert.Same(second, manager.SelectedModel);
        Assert.Equal(1, second.SortId);
        Assert.Equal(Resources.ResourceManager.GetString("ManagerRefreshFailed"), manager.ListMessage);

        _interceptor.BeforeRead = null;
        await using var scope = _services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.Equal(_secondTeamId, await database.Set<TeamEntity>().Select(team => team.Id).SingleAsync(token));
    }

    private static Task RunCommandAsync(TeamsManagerViewModel manager, DelegateCommand command, CancellationToken token)
        => RunListActionAsync(manager, command.Execute, token);

    private static Task RunListActionAsync(TeamsManagerViewModel manager, Action start, CancellationToken token)
        => RunListActionAsync(manager, () => manager.IsBusy, start, token);

    private static async Task RunListActionAsync(
        INotifyPropertyChanged manager, Func<bool> isBusy, Action start, CancellationToken token)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(TeamsManagerViewModel.IsBusy) && !isBusy()) completed.TrySetResult();
        }

        manager.PropertyChanged += OnPropertyChanged;
        try
        {
            start();
            if (isBusy()) await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            manager.PropertyChanged -= OnPropertyChanged;
        }
    }

    private TeamsManagerViewModel CreateManager(IRegionManager? regions = null)
    {
        var first = new Team { Id = _firstTeamId, Name = "first team" };
        return new TeamsManagerViewModel(_services.GetRequiredService<IUnitOfWorkFactory>(), new Mapper(),
            null!, regions ?? new RegionManager())
        {
            Models = [first, new Team { Id = _secondTeamId, Name = "second team" }],
            SelectedModel = first,
        };
    }

    private sealed class PendingEditorNavigation(IRegion region) : IRegionNavigationService
    {
        private Action<NavigationResult>? _complete;

        public IRegion Region { get; set; } = region;
        public IRegionNavigationJournal Journal { get; } = new RegionNavigationJournal();
        public NavigationContext? LastRequest { get; private set; }
        public int Requests { get; private set; }
        public event EventHandler<RegionNavigationEventArgs> Navigating { add { } remove { } }
        public event EventHandler<RegionNavigationEventArgs> Navigated { add { } remove { } }
        public event EventHandler<RegionNavigationFailedEventArgs> NavigationFailed { add { } remove { } }

        public void RequestNavigate(Uri target, Action<NavigationResult> callback, INavigationParameters parameters)
        {
            Requests++;
            LastRequest = new NavigationContext(this, target, parameters);
            _complete = callback;
        }

        public void Complete(NavigationResult result)
        {
            var complete = _complete;
            _complete = null;
            complete?.Invoke(result);
        }
    }

    private sealed class ListCommandInterceptor : DbCommandInterceptor
    {
        public Func<CancellationToken, Task>? BeforeRead { get; set; }
        public Func<CancellationToken, Task>? BeforeDelete { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (BeforeRead is { } beforeRead) await beforeRead(cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase) &&
                BeforeDelete is { } beforeDelete)
            {
                await beforeDelete(cancellationToken);
            }

            return result;
        }
    }
}
