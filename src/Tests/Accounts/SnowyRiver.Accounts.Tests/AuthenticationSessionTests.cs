using System.Data.Common;
using MapsterMapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SnowyRiver.Accounts.EntityFramework;
using SnowyRiver.Accounts.Services;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.Domain.Shared.Services;
using SnowyRiver.EF.DataAccess.Abstractions;
using SnowyRiver.EF.DataAccess.Extensions;

namespace SnowyRiver.Accounts.Tests;

public sealed class AuthenticationSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavingAnAccountClearsTheTeamBeforeNotifyingObservers(bool switchAccount)
    {
        var authentication = new SessionAuthentication();
        ICurrentUserServices actor = authentication;
        var firstTeam = new Team { Id = Guid.NewGuid() };
        var firstUser = new User { Id = Guid.NewGuid(), Teams = [firstTeam] };
        authentication.PublishUser(firstUser);

        var observed = new List<(string? Name, Guid? UserId, Guid? TeamId)>();
        authentication.PropertyChanged += (_, args) => observed.Add((args.PropertyName, actor.UserId, actor.TeamId));
        await authentication.ChangeTeamAsync(firstTeam, TestContext.Current.CancellationToken);
        Assert.Contains((nameof(authentication.TeamId), firstUser.Id, firstTeam.Id), observed);
        observed.Clear();

        var nextUser = switchAccount ? new User { Id = Guid.NewGuid() } : null;
        if (switchAccount) authentication.PublishUser(nextUser);
        else await authentication.LogoutAsync();

        Assert.Same(nextUser, authentication.User);
        Assert.Null(authentication.Team);
        Assert.Null(actor.TeamId);
        Assert.Equal(nextUser?.Id, actor.UserId);
        Assert.Contains(observed, change => change.Name == nameof(authentication.User));
        Assert.Contains(observed, change => change.Name == nameof(authentication.UserId));
        Assert.Contains(observed, change => change.Name == nameof(authentication.IsAuthenticated));
        Assert.Contains(observed, change => change.Name == nameof(authentication.Team));
        Assert.Contains(observed, change => change.Name == nameof(authentication.TeamId));
        Assert.All(observed, change =>
        {
            Assert.Equal(nextUser?.Id, change.UserId);
            Assert.Null(change.TeamId);
        });
    }

    [Fact]
    public async Task RefreshingTheSameAccountKeepsTheSelectedTeam()
    {
        var authentication = new SessionAuthentication();
        var userId = Guid.NewGuid();
        var team = new Team { Id = Guid.NewGuid() };
        authentication.PublishUser(new User { Id = userId, Teams = [team] });
        await authentication.ChangeTeamAsync(team, TestContext.Current.CancellationToken);
        var refreshedUser = new User { Id = userId, Name = "updated name", Teams = [team] };
        var notifications = new List<string?>();
        authentication.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        authentication.PublishUser(refreshedUser);

        Assert.Same(refreshedUser, authentication.User);
        Assert.Same(team, authentication.Team);
        Assert.Equal(team.Id, authentication.TeamId);
        Assert.DoesNotContain(nameof(authentication.TeamId), notifications);
        Assert.DoesNotContain(nameof(authentication.UserId), notifications);
    }

    [Fact]
    public async Task CancelingAnAccountLookupCompletesTheLoginAttempt()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"account-lookup-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync(token);
        var interceptor = new AccountLookupInterceptor();
        var services = new ServiceCollection();
        services.AddDbContext<AccountsDbContext>(options => options.UseSqlite(connectionString).AddInterceptors(interceptor));
        services.AddScoped<DbContext, AccountsDbContext>();
        services.AddUnitOfWorkFactory();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using (var scope = provider.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            await database.Database.EnsureCreatedAsync(token);
        }
        var authentication = new AuthenticationService(provider.GetRequiredService<IUnitOfWorkFactory>(), new Mapper());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        interceptor.BeforeRead = pendingToken =>
        {
            started.TrySetResult();
            return release.Task.WaitAsync(pendingToken);
        };

        var login = authentication.LoginAsync("missing-account", string.Empty, cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            await cancellation.CancelAsync();

            Assert.Equal((false, LoginFailedReason.UnKnow), await login.WaitAsync(TimeSpan.FromSeconds(3), token));
            Assert.Null(authentication.User);
        }
        finally
        {
            interceptor.BeforeRead = null;
            release.TrySetResult();
        }

        Assert.Equal((false, LoginFailedReason.NotFoundUser),
            await authentication.LoginAsync("missing-account", string.Empty, token));
    }

    private sealed class AccountLookupInterceptor : DbCommandInterceptor
    {
        public Func<CancellationToken, Task>? BeforeRead { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (BeforeRead is { } beforeRead) await beforeRead(cancellationToken);
            return result;
        }
    }

    private sealed class SessionAuthentication() : AuthenticationService(null!, new Mapper())
    {
        public void PublishUser(User? user) => User = user;
    }
}
