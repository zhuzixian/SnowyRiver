using System.Data.Common;
using System.IO;
using System.Resources;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Prism.Container.DryIoc;
using Prism.Ioc;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Manager;
using SnowyRiver.Accounts.Manager.EntityFramework;
using SnowyRiver.Accounts.Manager.ViewModels;
using SnowyRiver.Accounts.Domain.Entities;
using SnowyRiver.Accounts.Domain.Helpers;
using SplashRegions = SnowyRiver.WPF.Modules.Splash.RegionNames;
using SplashViews = SnowyRiver.WPF.Modules.Splash.ViewNames;

namespace SnowyRiver.Accounts.Tests;

public sealed class StartupMigrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialCredentialsRejectUnrelatedPendingChangesWithoutCommittingThem(bool autoDetectChanges)
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(token);
        var options = new DbContextOptionsBuilder<AccountsManagerDbContext>().UseSqlite(connection).Options;
        await using var database = new AccountsManagerDbContext(options);
        await DbMigrator.MigrateAsync(database, token);
        var role = new Role { Name = "Original role" };
        database.Add(role);
        await database.SaveChangesAsync(token);
        database.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        role.Name = "Pending role edit";

        await Assert.ThrowsAsync<InvalidOperationException>(() => DbMigrator.SetInitialCredentialsAsync(database,
            InitialCredentialSetup.CreateFirstAccount, null, "temporary setup password", token));
        Assert.Equal("Pending role edit", role.Name);
        Assert.Equal(EntityState.Modified, database.Entry(role).State);

        await using var verification = new AccountsManagerDbContext(options);
        Assert.Empty(await verification.Users.ToListAsync(token));
        Assert.Equal("Original role", (await verification.Set<Role>().SingleAsync(token)).Name);
        await database.SaveChangesAsync(token);
        Assert.True(await DbMigrator.SetInitialCredentialsAsync(database, InitialCredentialSetup.CreateFirstAccount,
            null, "temporary setup password", token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledInitialCredentialsRollBackBeforeConcurrentRetry(bool replacing)
    {
        var token = TestContext.Current.CancellationToken;
        var rounds = Enumerable.Range(0, 6).Select(_ => Task.Run(() => VerifyCancelledSetupAsync(replacing, token), token));
        await Task.WhenAll(rounds);
    }

    private static async Task VerifyCancelledSetupAsync(bool replacing, CancellationToken token)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pause = new PauseCompletedSave();
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Guid.NewGuid().ToString("N"),
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString();
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync(token);
        var options = new DbContextOptionsBuilder<AccountsManagerDbContext>().UseSqlite(connectionString).Options;
        await using var database = new AccountsManagerDbContext(new DbContextOptionsBuilder<AccountsManagerDbContext>(options)
            .AddInterceptors(pause).Options);
        await DbMigrator.MigrateAsync(database, token);

        const string formerDefault = "admin";
        User? original = null;
        if (replacing)
        {
            var salt = PasswordHelper.CreateSalt();
            original = new User { Name = "admin", PasswordSalt = salt, Password = PasswordHelper.CreatePassword(formerDefault, salt) };
            database.Users.Add(original);
            await database.SaveChangesAsync(token);
        }

        var setup = await DbMigrator.GetInitialCredentialSetupAsync(database, token);
        var current = replacing ? formerDefault : null;
        var originalSalt = original?.PasswordSalt;
        var originalPassword = original?.Password;
        pause.Armed = true;
        var cancelled = DbMigrator.SetInitialCredentialsAsync(database, setup, current,
            "cancelled test credential", cancellation.Token);
        try
        {
            await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await cancellation.CancelAsync();
        }
        finally
        {
            pause.Resume.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(database.ChangeTracker.HasChanges());

        await using var contender = new AccountsManagerDbContext(options);
        var afterCancellation = await contender.Users.AsNoTracking().SingleOrDefaultAsync(token);
        if (original is null)
            Assert.Null(afterCancellation);
        else
        {
            Assert.NotNull(afterCancellation);
            Assert.Equal(original.Id, afterCancellation.Id);
            Assert.Equal(originalSalt, afterCancellation.PasswordSalt);
            Assert.Equal(originalPassword, afterCancellation.Password);
        }
        Assert.Equal(setup, await DbMigrator.GetInitialCredentialSetupAsync(contender, token));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string first = "first test credential";
        const string second = "second test credential";
        async Task<bool> RetryAsync(AccountsManagerDbContext context, string password)
        {
            await start.Task.WaitAsync(token);
            return await DbMigrator.SetInitialCredentialsAsync(context, setup, current, password, token);
        }

        var retry = RetryAsync(database, first);
        var competingRetry = RetryAsync(contender, second);
        start.SetResult();
        var results = await Task.WhenAll(retry, competingRetry);
        Assert.Single(results, succeeded => succeeded);
        var saved = await contender.Users.AsNoTracking().SingleAsync(token);
        if (original is not null) Assert.Equal(original.Id, saved.Id);
        Assert.True(PasswordHelper.VerifyPassword(results[0] ? first : second, saved.PasswordSalt, saved.Password));
        Assert.Equal(InitialCredentialSetup.None, await DbMigrator.GetInitialCredentialSetupAsync(contender, token));
    }

    private sealed class PauseCompletedSave : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                Armed = false;
                Reached.SetResult();
                await Resume.Task;
            }
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialCredentialsCanBeRetriedInTheSameContextAfterSaveFails(bool replacing)
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(token);
        var fail = new FailCompletedSave();
        await using var database = new AccountsManagerDbContext(new DbContextOptionsBuilder<AccountsManagerDbContext>()
            .UseSqlite(connection).AddInterceptors(fail).Options);
        await DbMigrator.MigrateAsync(database, token);

        const string formerDefault = "admin";
        if (replacing)
        {
            var salt = PasswordHelper.CreateSalt();
            database.Users.Add(new User
            {
                Name = "admin",
                PasswordSalt = salt,
                Password = PasswordHelper.CreatePassword(formerDefault, salt),
            });
            await database.SaveChangesAsync(token);
        }

        var setup = await DbMigrator.GetInitialCredentialSetupAsync(database, token);
        var current = replacing ? formerDefault : null;
        const string replacement = "initial credential retry test password";
        fail.Armed = true;
        await Assert.ThrowsAsync<IOException>(() => DbMigrator.SetInitialCredentialsAsync(database, setup, current, replacement, token));
        Assert.False(database.ChangeTracker.HasChanges());
        Assert.Equal(setup, await DbMigrator.GetInitialCredentialSetupAsync(database, token));
        Assert.True(await DbMigrator.SetInitialCredentialsAsync(database, setup, current, replacement, token));

        var saved = await database.Users.AsNoTracking().SingleAsync(token);
        Assert.True(PasswordHelper.VerifyPassword(replacement, saved.PasswordSalt, saved.Password));
    }

    private sealed class FailCompletedSave : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed) return base.SavedChangesAsync(eventData, result, cancellationToken);
            Armed = false;
            throw new IOException("Test failure before the outer transaction commits.");
        }
    }

    [Fact]
    public async Task ANewDatabaseStaysEmptyUntilSetupAndChangingTheLegacyPasswordKeepsTheUser()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(token);
        await using var database = new AccountsManagerDbContext(new DbContextOptionsBuilder<AccountsManagerDbContext>()
            .UseSqlite(connection).Options);
        await DbMigrator.MigrateAsync(database, token);
        Assert.Empty(await database.Users.ToListAsync(token));
        Assert.Equal(InitialCredentialSetup.CreateFirstAccount, await DbMigrator.GetInitialCredentialSetupAsync(database, token));

        const string formerDefault = "admin";
        var salt = PasswordHelper.CreateSalt();
        var account = new User
        {
            Name = "admin",
            PasswordSalt = salt,
            Password = PasswordHelper.CreatePassword(formerDefault, salt),
        };
        database.Users.Add(account);
        await database.SaveChangesAsync(token);
        var setup = await DbMigrator.GetInitialCredentialSetupAsync(database, token);
        Assert.Equal(InitialCredentialSetup.ReplaceLegacyPassword, setup);
        const string replacement = "legacy replacement test password";

        Assert.False(await DbMigrator.SetInitialCredentialsAsync(database, setup, "incorrect", replacement, token));
        Assert.True(await DbMigrator.SetInitialCredentialsAsync(database, setup, formerDefault, replacement, token));
        var saved = await database.Users.AsNoTracking().SingleAsync(token);
        Assert.Equal(account.Id, saved.Id);
        Assert.True(PasswordHelper.VerifyPassword(replacement, saved.PasswordSalt, saved.Password));
        Assert.Equal(InitialCredentialSetup.None, await DbMigrator.GetInitialCredentialSetupAsync(database, token));
    }

    [Fact]
    public Task MigrationFailureStopsStartupUntilARetrySucceeds()
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(() => VerifyMigrationAsync(token), token);
    }

    [Fact]
    public Task LeavingTheMigrationPageCancelsItsPendingNavigation()
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(() => VerifyLeavingAsync(token), token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FailedNavigationIsRetriedWithoutMigratingAgain(bool requestLogin)
        => WpfTestThread.RunAsync(() => VerifyNavigationRetry(requestLogin), TestContext.Current.CancellationToken);

    private static void VerifyNavigationRetry(bool requestLogin)
    {
        using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
        var container = new DryIocContainerExtension(dryIoc);
        container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();

        var region = new SingleActiveRegion { Name = SplashRegions.SplashContentRegion };
        var regionManager = new RegionManager();
        regionManager.Regions.Add(region);
        var viewModel = new CompletedMigration(regionManager, requestLogin);
        var migrationPage = new ContentControl { DataContext = viewModel };
        var loader = new StartupContentLoader(migrationPage);
        var navigation = new RegionNavigationService(container, loader, new RegionNavigationJournal()) { Region = region };
        region.NavigationService = navigation;

        NavigationResult? entered = null;
        navigation.RequestNavigate(new Uri(SplashViews.DbMigratorView, UriKind.Relative), result => entered = result,
            new NavigationParameters { { "Marker", "original parameters" } });

        Assert.True(entered?.Success, entered?.Exception?.ToString());
        Assert.Same(migrationPage, Assert.Single(region.ActiveViews));
        Assert.Equal(1, viewModel.MigrationCount);
        Assert.True(viewModel.RetryCommand.CanExecute());
        Assert.False(viewModel.IsProgressIndeterminate);
        var messages = new ResourceManager("SnowyRiver.WPF.Modules.Splash.Properties.StartupMessages", typeof(SplashViews).Assembly);
        Assert.Equal(messages.GetString("NavigationFailed"), viewModel.ProgressMessage);

        viewModel.RetryCommand.Execute();

        Assert.Equal(2, loader.Attempts);
        Assert.Equal(1, viewModel.MigrationCount);
        Assert.False(viewModel.RetryCommand.CanExecute());
        Assert.Same(loader.NextPage, Assert.Single(region.ActiveViews));
        var expectedView = requestLogin ? Modules.Manager.ViewNames.LoginView : SplashViews.InitializationView;
        var destination = Assert.IsType<NavigationContext>(loader.LastDestination);
        Assert.Equal(expectedView, destination.Uri.OriginalString);
        if (requestLogin)
        {
            var next = destination.Parameters.GetValue<Func<Task<NavigationResult>>>(
                nameof(Modules.Manager.ViewModels.LoginViewModel.NextNavigationAsync));
            Assert.NotNull(next);
        }
        else
        {
            Assert.Equal("original parameters", destination.Parameters.GetValue<string>("Marker"));
        }
    }

    private static async Task VerifyLeavingAsync(CancellationToken token)
    {
        var region = new Region { Name = SplashRegions.SplashContentRegion };
        var navigation = new StartupNavigation(region);
        region.NavigationService = navigation;
        var regionManager = new RegionManager();
        regionManager.Regions.Add(region);
        var viewModel = new DelayedMigration(regionManager);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.IsProgressIndeterminate) && !viewModel.IsProgressIndeterminate)
                stopped.TrySetResult();
        };
        var context = new NavigationContext(navigation, new Uri("Migration", UriKind.Relative));
        viewModel.OnNavigatedTo(context);
        var migrationToken = await viewModel.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        viewModel.OnNavigatedFrom(context);
        viewModel.Finish.TrySetResult();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.True(migrationToken.IsCancellationRequested);
        Assert.False(viewModel.CanRetry);
        Assert.False(navigation.NextView.Task.IsCompleted);
    }

    private static async Task VerifyMigrationAsync(CancellationToken token)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"account-startup-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString();
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync(token);

        var interceptor = new MigrationConnectionInterceptor();
        var services = new ServiceCollection();
        services.AddDbContext<AccountsManagerDbContext>(options => options.UseSqlite(connectionString).AddInterceptors(interceptor));
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        var region = new Region { Name = SplashRegions.SplashContentRegion };
        var navigation = new StartupNavigation(region);
        region.NavigationService = navigation;
        var regionManager = new RegionManager();
        regionManager.Regions.Add(region);
        var viewModel = new SetupMigration(provider.GetRequiredService<IServiceScopeFactory>(), regionManager);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.CanRetry) && viewModel.CanRetry) failed.TrySetResult();
        };

        viewModel.OnNavigatedTo(new NavigationContext(navigation, new Uri("Migration", UriKind.Relative)));
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.False(viewModel.IsProgressIndeterminate);
        Assert.NotEmpty(viewModel.ProgressMessage);
        Assert.True(viewModel.RetryCommand.CanExecute());
        Assert.False(navigation.NextView.Task.IsCompleted);

        viewModel.RetryCommand.Execute();
        try
        {
            await interceptor.RetryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.True(viewModel.IsProgressIndeterminate);
            Assert.False(viewModel.RetryCommand.CanExecute());
            viewModel.RetryCommand.Execute();
            Assert.Equal(2, interceptor.OpenAttempts);
        }
        finally
        {
            interceptor.ResumeRetry.TrySetResult();
        }

        var nextView = await navigation.NextView.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.Equal(Modules.Manager.ViewNames.LoginView, nextView.OriginalString);

        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AccountsManagerDbContext>();
        Assert.Empty(await database.Database.GetPendingMigrationsAsync(token));
        Assert.Equal(1, await database.Users.CountAsync(token));
        Assert.Equal(1, viewModel.PromptCount);
        Assert.Equal(InitialCredentialSetup.None, await DbMigrator.GetInitialCredentialSetupAsync(database, token));
        await DbMigrator.MigrateAsync(database, token);
        Assert.Equal(1, await database.Users.CountAsync(token));
    }

    private sealed class SetupMigration(IServiceScopeFactory scopeFactory, IRegionManager regionManager)
        : DbMigratorViewModel(scopeFactory, regionManager)
    {
        public int PromptCount { get; private set; }

        protected override (string? Current, string New)? RequestInitialCredentials(InitialCredentialSetup setup,
            CancellationToken cancellationToken)
        {
            PromptCount++;
            Assert.Equal(InitialCredentialSetup.CreateFirstAccount, setup);
            return (null, "first startup test password");
        }
    }

    private sealed class CompletedMigration(IRegionManager regionManager, bool requestLogin)
        : SnowyRiver.WPF.Modules.Splash.ViewModels.DbMigratorViewModel(regionManager)
    {
        public int MigrationCount { get; private set; }

        protected override bool IsRequestNavigateToLoginView => requestLogin;

        protected override Task MigrateAsync(CancellationToken cancellationToken = default)
        {
            MigrationCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class StartupContentLoader(ContentControl migrationPage) : IRegionNavigationContentLoader
    {
        public object NextPage { get; } = new();
        public int Attempts { get; private set; }
        public NavigationContext? LastDestination { get; private set; }

        public object LoadContent(IRegion region, NavigationContext context)
        {
            if (context.Uri.OriginalString == SplashViews.DbMigratorView)
            {
                region.Add(migrationPage);
                return migrationPage;
            }

            LastDestination = context;
            Attempts++;
            if (Attempts == 1) throw new InvalidOperationException("Test startup navigation failure.");

            region.Add(NextPage);
            return NextPage;
        }
    }

    private sealed class DelayedMigration(IRegionManager regionManager)
        : SnowyRiver.WPF.Modules.Splash.ViewModels.DbMigratorViewModel(regionManager)
    {
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task MigrateAsync(CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(cancellationToken);
            return Finish.Task;
        }
    }

    private sealed class MigrationConnectionInterceptor : DbConnectionInterceptor
    {
        public int OpenAttempts { get; private set; }
        public TaskCompletionSource RetryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeRetry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            OpenAttempts++;
            if (OpenAttempts == 1) throw new InvalidOperationException("Test database connection failure.");
            if (OpenAttempts == 2)
            {
                RetryStarted.TrySetResult();
                await ResumeRetry.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class StartupNavigation(IRegion region) : IRegionNavigationService
    {
        public IRegion Region { get; set; } = region;
        public IRegionNavigationJournal Journal { get; } = new RegionNavigationJournal();
        public TaskCompletionSource<Uri> NextView { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<RegionNavigationEventArgs> Navigating { add { } remove { } }
        public event EventHandler<RegionNavigationEventArgs> Navigated { add { } remove { } }
        public event EventHandler<RegionNavigationFailedEventArgs> NavigationFailed { add { } remove { } }

        public void RequestNavigate(Uri target, Action<NavigationResult> callback, INavigationParameters parameters)
        {
            NextView.TrySetResult(target);
            callback(new NavigationResult(new NavigationContext(this, target, parameters), true));
        }
    }
}
