using System.Data.Common;
using DryIoc.Microsoft.DependencyInjection;
using Mapster;
using MapsterMapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Prism.Container.DryIoc;
using Prism.Ioc;
using Prism.Navigation;
using Prism.Navigation.Regions;
using Prism.Navigation.Regions.Behaviors;
using SnowyRiver.Accounts.EntityFramework;
using SnowyRiver.Accounts.Modules.Manager;
using SnowyRiver.Accounts.Modules.Manager.Properties;
using SnowyRiver.Accounts.Modules.Manager.ViewModels;
using SnowyRiver.EF.DataAccess.Abstractions;
using SnowyRiver.EF.DataAccess.Extensions;
using PermissionEntity = SnowyRiver.Accounts.Domain.Entities.Permission;
using PermissionModel = SnowyRiver.Accounts.Services.Interfaces.Permission;
using RoleEntity = SnowyRiver.Accounts.Domain.Entities.Role;
using RoleModel = SnowyRiver.Accounts.Services.Interfaces.Role;
using TeamEntity = SnowyRiver.Accounts.Domain.Entities.Team;
using TeamModel = SnowyRiver.Accounts.Services.Interfaces.Team;
using UserEntity = SnowyRiver.Accounts.Domain.Entities.User;
using UserModel = SnowyRiver.Accounts.Services.Interfaces.User;

namespace SnowyRiver.Accounts.Tests;

public sealed class EditorSaveTests : IAsyncLifetime
{
    private readonly Guid _teamId = Guid.NewGuid();
    private readonly Guid _permissionId = Guid.NewGuid();
    private readonly SaveInterceptor _interceptor = new();
    private readonly CandidateQueryInterceptor _candidateQueries = new();
    private readonly SqliteConnection _anchor;
    private readonly ServiceProvider _services;

    public EditorSaveTests()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"account-editors-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString();
        _anchor = new SqliteConnection(connectionString);

        var services = new ServiceCollection();
        services.AddDbContext<AccountsDbContext>(options =>
            options.UseSqlite(connectionString).AddInterceptors(_interceptor, _candidateQueries));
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
        database.Add(new TeamEntity { Id = _teamId, Name = "original team" });
        database.Add(new PermissionEntity { Id = _permissionId, Name = "original permission", Code = "READ" });
        await database.SaveChangesAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _anchor.DisposeAsync();
    }

    [Fact]
    public async Task FailedAndCanceledUserEditsStayOutOfTheList()
    {
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        await using (var scope = _services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var team = await database.Teams.SingleAsync(token);
            var permission = await database.Permissions.SingleAsync(token);
            var role = new RoleEntity { Id = roleId, Name = "existing role", Permissions = [permission] };
            database.Add(new UserEntity
            {
                Id = userId, Name = "listed user", Password = "stored test hash", PasswordSalt = "stored test salt",
                Roles = [role], Teams = [team],
            });
            await database.SaveChangesAsync(token);
        }

        var navigation = new EditorNavigation();
        var region = new Region { Name = RegionNames.UsersManagerViewRegion, NavigationService = navigation };
        navigation.Region = region;
        var regions = new RegionManager();
        regions.Regions.Add(region);
        var mapping = new TypeAdapterConfig();
        mapping.Default.PreserveReference(true);
        var manager = new UsersManagerViewModel(Factory, new Mapper(mapping), null!, regions);
        var listContext = new NavigationContext(navigation, new Uri("List", UriKind.Relative));
        await RefreshListAsync();
        var listed = Assert.Single(manager.Models);
        Assert.Empty(listed.Password);
        Assert.Empty(listed.PasswordSalt);
        manager.SelectedModel = listed;

        manager.UpdateCommand.Execute();

        var request = Assert.IsType<NavigationContext>(navigation.LastRequest);
        var editor = new UserEditor(Factory);
        await editor.NavigateAsync(request, token);
        var draft = editor.Model;
        Assert.NotSame(listed, draft);
        Assert.Equal(userId, draft.Id);
        var draftRole = Assert.Single(draft.Roles);
        var draftTeam = Assert.Single(draft.Teams);
        Assert.NotSame(Assert.Single(listed.Roles), draftRole);
        Assert.NotSame(Assert.Single(listed.Teams), draftTeam);
        Assert.Empty(draftRole.Permissions);
        Assert.Empty(draftRole.Users);
        Assert.Empty(draftTeam.Users);
        Assert.True(Assert.Single(editor.Roles).IsSelected);
        Assert.True(Assert.Single(editor.Teams).IsSelected);
        Assert.Empty(draft.Password);
        Assert.Empty(draft.PasswordSalt);

        draft.Name = "unsaved name";
        draft.NewPassword = "unsaved test password";
        _interceptor.BeforeSave = _ => Task.FromException(new DbUpdateException("test write failure"));
        await editor.SaveForTestAsync(token);

        Assert.Equal(Resources.ResourceManager.GetString("EditorSaveFailed"), editor.SaveMessage);
        Assert.Equal("unsaved name", editor.Model.Name);
        Assert.Equal("listed user", listed.Name);
        Assert.Empty(listed.NewPassword);

        editor.BackCommand.Execute();
        editor.OnNavigatedFrom(request);
        _candidateQueries.BeforeRead = (_, _) => Task.FromException(new InvalidOperationException("test refresh failure"));
        await RefreshListAsync();

        Assert.Equal(Resources.ResourceManager.GetString("ManagerRefreshFailed"), manager.ListMessage);
        Assert.Same(listed, Assert.Single(manager.Models));
        manager.UpdateCommand.Execute();
        var reopened = Assert.IsType<UserModel>(navigation.LastRequest?.Parameters.GetValue<UserModel>("Model"));
        Assert.NotSame(draft, reopened);
        Assert.Equal("listed user", reopened.Name);
        Assert.Empty(reopened.NewPassword);

        async Task RefreshListAsync()
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.PropertyChanged += OnPropertyChanged;
            try
            {
                manager.OnNavigatedTo(listContext);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            finally
            {
                manager.PropertyChanged -= OnPropertyChanged;
            }

            void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(manager.IsBusy) && !manager.IsBusy) ready.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task UserEditorPublishesSelectedOptionsWithoutReadingMemberProfiles()
    {
        var token = TestContext.Current.CancellationToken;
        var role = new RoleEntity { Id = Guid.NewGuid(), Name = "assigned role" };
        var otherRole = new RoleEntity { Id = Guid.NewGuid(), Name = "other role" };
        var otherTeam = new TeamEntity { Id = Guid.NewGuid(), Name = "other team" };
        var user = new UserEntity { Id = Guid.NewGuid(), Name = "assigned user", Roles = [role] };
        await using (var scope = _services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            user.Teams.Add(await database.Teams.SingleAsync(token));
            database.AddRange(user, otherRole, otherTeam);
            await database.SaveChangesAsync(token);
        }

        var model = new UserModel
        {
            Id = user.Id,
            Roles = [new RoleModel { Id = role.Id }],
            Teams = [new TeamModel { Id = _teamId }],
        };
        var editor = new UserEditor(Factory);
        var context = new EditorNavigation().CreateContext(model);
        var rolesPublished = new TaskCompletionSource<(Guid, string, bool)[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var teamsPublished = new TaskCompletionSource<(Guid, string, bool)[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(editor.Roles) && editor.Roles.Count != 0)
                rolesPublished.TrySetResult(editor.Roles.Select(option => (option.Id, option.Name, option.IsSelected)).ToArray());
            if (args.PropertyName == nameof(editor.Teams) && editor.Teams.Count != 0)
                teamsPublished.TrySetResult(editor.Teams.Select(option => (option.Id, option.Name, option.IsSelected)).ToArray());
            if (args.PropertyName == nameof(editor.CanEdit) && editor.CanEdit)
                ready.TrySetResult();
        };

        var teamsReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTeamsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _candidateQueries.BeforeRead = (sql, cancellationToken) =>
        {
            if (!sql.Contains("FROM \"Accounts_Teams\"", StringComparison.Ordinal)) return Task.CompletedTask;
            teamsReadStarted.TrySetResult();
            return releaseTeamsRead.Task.WaitAsync(cancellationToken);
        };
        _candidateQueries.Commands.Clear();
        editor.OnNavigatedTo(context);
        try
        {
            await teamsReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.True(editor.IsLoadingOptions);
            Assert.False(editor.RetryOptionsCommand.CanExecute());
            Assert.False(editor.SaveCommand.CanExecute());
            Assert.True(editor.BackCommand.CanExecute());
            editor.ConfirmNavigationRequest(context, Assert.True);
            await editor.SaveForTestAsync(token);
            Assert.Equal(2, _candidateQueries.Commands.Count);
        }
        finally
        {
            releaseTeamsRead.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.False(editor.IsLoadingOptions);
        Assert.True(editor.SaveCommand.CanExecute());
        var roles = await rolesPublished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var teams = await teamsPublished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(2, roles.Length);
        Assert.Contains((role.Id, role.Name, true), roles);
        Assert.Contains((otherRole.Id, otherRole.Name, false), roles);
        Assert.Equal(2, teams.Length);
        Assert.Contains((_teamId, "original team", true), teams);
        Assert.Contains((otherTeam.Id, otherTeam.Name, false), teams);
        Assert.Equal(2, _candidateQueries.Commands.Count);
        Assert.All(_candidateQueries.Commands, sql => Assert.DoesNotContain("Accounts_User", sql));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TeamSettingsControlUserQueriesAndMembershipEdits(bool teamsEnabled, bool replaceTeam)
    {
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.NewGuid();
        var role = new RoleEntity { Id = Guid.NewGuid(), Name = "assigned role" };
        var replacement = new TeamEntity { Id = Guid.NewGuid(), Name = "replacement team" };
        await using (var scope = _services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var team = await database.Teams.SingleAsync(token);
            database.AddRange(new UserEntity { Id = userId, Name = "original user", Roles = [role], Teams = [team] },
                replacement);
            await database.SaveChangesAsync(token);
        }

        var mapping = new TypeAdapterConfig();
        mapping.Default.PreserveReference(true);
        var navigation = new EditorNavigation();
        var manager = new UsersManagerViewModel(Factory, new Mapper(mapping), null!, new RegionManager());
        var listReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(manager.IsBusy) && !manager.IsBusy) listReady.TrySetResult();
        };
        _candidateQueries.Commands.Clear();
        manager.OnNavigatedTo(new NavigationContext(navigation, new Uri("Users", UriKind.Relative),
            new NavigationParameters { { nameof(manager.TeamsEnable), teamsEnabled } }));
        await listReady.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.Empty(manager.ListMessage);
        Assert.Equal(teamsEnabled, manager.TeamsEnable);
        var model = Assert.Single(manager.Models);
        Assert.Equal(userId, model.Id);
        var listedRole = Assert.Single(model.Roles);
        Assert.Equal((role.Id, role.Name), (listedRole.Id, listedRole.Name));
        if (teamsEnabled)
        {
            var listedTeam = Assert.Single(model.Teams);
            Assert.Equal((_teamId, "original team"), (listedTeam.Id, listedTeam.Name));
        }
        else
        {
            Assert.Empty(model.Teams);
        }
        Assert.Equal(teamsEnabled, _candidateQueries.Commands.Any(sql => sql.Contains("Accounts_UserTeams", StringComparison.Ordinal)));
        Assert.NotEmpty(_candidateQueries.Commands);
        Assert.All(_candidateQueries.Commands, sql =>
        {
            Assert.DoesNotContain("Password", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Accounts_Permissions", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("Accounts_RolePermissions", sql, StringComparison.Ordinal);
        });

        var editor = new UserEditor(Factory);
        _candidateQueries.Commands.Clear();
        await editor.NavigateAsync(navigation.CreateContext(model, teamsEnabled), token);
        Assert.Equal(teamsEnabled, editor.Teams.Any());
        Assert.Equal(teamsEnabled, _candidateQueries.Commands.Any(sql => sql.Contains("Accounts_Teams", StringComparison.Ordinal)));
        if (replaceTeam)
        {
            foreach (var team in editor.Teams)
            {
                team.IsSelected = team.Id == replacement.Id;
            }
        }

        model.Name = "renamed user";
        _candidateQueries.Commands.Clear();
        await editor.SaveForTestAsync(token);

        Assert.Empty(editor.SaveMessage);
        Assert.Equal(1, navigation.BackCount);
        Assert.Equal(teamsEnabled, _candidateQueries.Commands.Any(sql => sql.Contains("Accounts_UserTeams", StringComparison.Ordinal)));
        Assert.Equal(replaceTeam ? 2 : 1,
            _candidateQueries.Commands.Count(sql => sql.StartsWith("SELECT", StringComparison.Ordinal)));
        await using var readScope = _services.CreateAsyncScope();
        var stored = await readScope.ServiceProvider.GetRequiredService<AccountsDbContext>().Users
            .Include(user => user.Teams).Include(user => user.Roles).SingleAsync(token);
        Assert.Equal("renamed user", stored.Name);
        Assert.Equal(role.Id, Assert.Single(stored.Roles).Id);
        Assert.Equal(replaceTeam ? replacement.Id : _teamId, Assert.Single(stored.Teams).Id);
    }

    [Fact]
    public async Task SavingUserSelectionsPreservesMembershipChangesFromAnotherSession()
    {
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.NewGuid();
        var originalRole = new RoleEntity { Id = Guid.NewGuid(), Name = "original role" };
        var otherRole = new RoleEntity { Id = Guid.NewGuid(), Name = "role added elsewhere" };
        var selectedRole = new RoleEntity { Id = Guid.NewGuid(), Name = "role added in editor" };
        var otherTeam = new TeamEntity { Id = Guid.NewGuid(), Name = "team added elsewhere" };
        await using (var seedScope = _services.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var originalTeam = await db.Teams.SingleAsync(token);
            db.AddRange(new UserEntity { Id = userId, Name = "original user", Roles = [originalRole], Teams = [originalTeam] },
                otherRole, selectedRole, otherTeam);
            await db.SaveChangesAsync(token);
        }

        var navigation = new EditorNavigation();
        var editor = new UserEditor(Factory);
        var model = new UserModel
        {
            Id = userId,
            Name = "original user",
            Roles = [new RoleModel { Id = originalRole.Id }],
            Teams = [new TeamModel { Id = _teamId }],
        };
        await editor.NavigateAsync(navigation.CreateContext(model, teamsEnabled: true), token);

        await using (var otherSession = _services.CreateAsyncScope())
        {
            var db = otherSession.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var user = await db.Users.Include(entity => entity.Roles).Include(entity => entity.Teams).SingleAsync(token);
            user.Name = "renamed elsewhere";
            user.Roles.Clear();
            user.Roles.Add(await db.Roles.SingleAsync(role => role.Id == otherRole.Id, token));
            user.Teams.Add(await db.Teams.SingleAsync(team => team.Id == otherTeam.Id, token));
            await db.SaveChangesAsync(token);
        }

        editor.Roles.Single(role => role.Id == selectedRole.Id).IsSelected = true;
        editor.Teams.Single(team => team.Id == _teamId).IsSelected = false;
        await editor.SaveForTestAsync(token);

        Assert.Empty(editor.SaveMessage);
        Assert.Equal(1, navigation.BackCount);
        await using var scope = _services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AccountsDbContext>().Users
            .Include(user => user.Roles).Include(user => user.Teams).SingleAsync(token);
        Assert.Equal("renamed elsewhere", stored.Name);
        Assert.Equal(new[] { otherRole.Id, selectedRole.Id }.Order(), stored.Roles.Select(role => role.Id).Order());
        Assert.Equal(otherTeam.Id, Assert.Single(stored.Teams).Id);
    }

    [Fact]
    public async Task RenamingARolePreservesPermissionChangesFromAnotherSession()
    {
        var token = TestContext.Current.CancellationToken;
        var roleId = Guid.NewGuid();
        var replacement = new PermissionEntity { Id = Guid.NewGuid(), Name = "replacement permission", Code = "WRITE" };
        await using (var seedScope = _services.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var permission = await db.Permissions.SingleAsync(token);
            db.AddRange(new RoleEntity { Id = roleId, Name = "original role", Permissions = [permission] }, replacement);
            await db.SaveChangesAsync(token);
        }

        var navigation = new EditorNavigation();
        var editor = new RoleEditor(Factory);
        var model = new RoleModel
        {
            Id = roleId,
            Name = "original role",
            Permissions = [new PermissionModel { Id = _permissionId }],
        };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(editor.CanEdit) && editor.CanEdit) ready.TrySetResult();
        };
        editor.OnNavigatedTo(navigation.CreateContext(model));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        await using (var otherSession = _services.CreateAsyncScope())
        {
            var db = otherSession.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var role = await db.Roles.Include(entity => entity.Permissions).SingleAsync(token);
            role.Permissions.Clear();
            role.Permissions.Add(await db.Permissions.SingleAsync(permission => permission.Id == replacement.Id, token));
            await db.SaveChangesAsync(token);
        }

        model.Name = "renamed role";
        await editor.SaveForTestAsync(token);

        Assert.Empty(editor.SaveMessage);
        Assert.Equal(1, navigation.BackCount);
        await using var scope = _services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AccountsDbContext>().Roles
            .Include(role => role.Permissions).SingleAsync(token);
        Assert.Equal("renamed role", stored.Name);
        Assert.Equal(replacement.Id, Assert.Single(stored.Permissions).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatingAUserReusesExistingAssignments(bool teamsEnabled)
    {
        var token = TestContext.Current.CancellationToken;
        var roleId = Guid.NewGuid();
        await using (var seedScope = _services.CreateAsyncScope())
        {
            var database = seedScope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            database.Add(new RoleEntity { Id = roleId, Name = "existing role" });
            await database.SaveChangesAsync(token);
        }

        var editor = new UserEditor(Factory);
        var navigation = new EditorNavigation();
        var model = new UserModel
        {
            Name = "new user",
            Roles = [new RoleModel { Id = roleId }],
            Teams = [new TeamModel { Id = _teamId }],
        };
        await editor.NavigateAsync(navigation.CreateContext(model, teamsEnabled), token);
        await editor.SaveForTestAsync(token);

        Assert.Empty(editor.SaveMessage);
        Assert.Equal(1, navigation.BackCount);
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        var stored = await db.Users.Include(user => user.Roles).Include(user => user.Teams).SingleAsync(token);
        Assert.Equal("new user", stored.Name);
        Assert.Equal(roleId, Assert.Single(stored.Roles).Id);
        Assert.Equal(teamsEnabled, stored.Teams.Any());
        Assert.All(stored.Teams, team => Assert.Equal(_teamId, team.Id));
        Assert.Equal(_teamId, (await db.Teams.SingleAsync(token)).Id);
        Assert.Equal(roleId, (await db.Roles.SingleAsync(token)).Id);
    }

    [Fact]
    public async Task CancelingThePermissionLookupLeavesANewRoleOpenForRetry()
    {
        var token = TestContext.Current.CancellationToken;
        var editor = new RoleEditor(Factory);
        var navigation = new EditorNavigation();
        var model = new RoleModel { Name = "new role", Permissions = [new PermissionModel { Id = _permissionId }] };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(editor.CanEdit) && editor.CanEdit) ready.TrySetResult();
        };
        editor.OnNavigatedTo(navigation.CreateContext(model));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _candidateQueries.BeforeRead = (sql, cancellationToken) =>
        {
            if (!sql.Contains("FROM \"Accounts_Permissions\"", StringComparison.Ordinal)) return Task.CompletedTask;
            started.TrySetResult();
            return release.Task.WaitAsync(cancellationToken);
        };
        using var saveCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var saving = editor.SaveForTestAsync(saveCancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            saveCancellation.Cancel();
            await saving.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            release.TrySetResult();
            _candidateQueries.BeforeRead = null;
        }

        Assert.True(editor.SaveCommand.CanExecute());
        Assert.Empty(editor.SaveMessage);
        Assert.Equal(0, navigation.BackCount);
        await using (var canceledScope = _services.CreateAsyncScope())
        {
            var database = canceledScope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            Assert.False(await database.Roles.AnyAsync(token));
        }

        await editor.SaveForTestAsync(token);

        Assert.Empty(editor.SaveMessage);
        Assert.Equal(1, navigation.BackCount);
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        var stored = await db.Roles.Include(role => role.Permissions).SingleAsync(token);
        Assert.Equal("new role", stored.Name);
        Assert.Equal(_permissionId, Assert.Single(stored.Permissions).Id);
        Assert.Equal(_permissionId, (await db.Permissions.SingleAsync(token)).Id);
    }

    [Fact]
    public async Task FailedPermissionLoadCanBeRetriedWithoutReplacingTheRoleDraft()
    {
        var token = TestContext.Current.CancellationToken;
        var roleId = Guid.NewGuid();
        await using (var scope = _services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var permission = await database.Permissions.SingleAsync(token);
            database.Add(new RoleEntity { Id = roleId, Name = "original role", Permissions = [permission] });
            await database.SaveChangesAsync(token);
        }

        var editor = new RoleEditor(Factory);
        var navigation = new EditorNavigation();
        var model = new RoleModel
        {
            Id = roleId,
            Name = "original role",
            Permissions = [new PermissionModel { Id = _permissionId }],
        };
        var context = navigation.CreateContext(model);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(editor.CanRetryOptions) && editor.CanRetryOptions)
                failed.TrySetResult();
            if (args.PropertyName == nameof(editor.CanEdit) && editor.CanEdit)
                ready.TrySetResult();
        };
        _candidateQueries.BeforeRead = (_, _) => Task.FromException(new InvalidOperationException("test read failure"));
        editor.OnNavigatedTo(context);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.False(editor.SaveCommand.CanExecute());
        Assert.True(editor.BackCommand.CanExecute());
        Assert.True(editor.RetryOptionsCommand.CanExecute());
        Assert.False(editor.IsLoadingOptions);
        Assert.Equal(Resources.ResourceManager.GetString("EditorLoadFailed"), editor.SaveMessage);
        _candidateQueries.BeforeRead = null;
        model.Name = "renamed role";
        await editor.SaveForTestAsync(token);

        var storedRole = await ReadRoleAsync();
        Assert.Equal("original role", storedRole.Name);
        Assert.Equal(_permissionId, Assert.Single(storedRole.Permissions).Id);

        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryReads = 0;
        _candidateQueries.BeforeRead = (_, cancellationToken) =>
        {
            retryReads++;
            retryStarted.TrySetResult();
            return releaseRetry.Task.WaitAsync(cancellationToken);
        };
        editor.RetryOptionsCommand.Execute();
        try
        {
            await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.True(editor.IsLoadingOptions);
            Assert.False(editor.RetryOptionsCommand.CanExecute());
            Assert.False(editor.SaveCommand.CanExecute());
            editor.RetryOptionsCommand.Execute();
            Assert.Equal(1, retryReads);
            Assert.Equal(0, navigation.BackCount);
        }
        finally
        {
            releaseRetry.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            _candidateQueries.BeforeRead = null;
        }

        Assert.False(editor.IsLoadingOptions);
        Assert.False(editor.RetryOptionsCommand.CanExecute());
        Assert.Same(model, editor.Model);
        Assert.Equal("renamed role", editor.Model.Name);
        Assert.Empty(editor.SaveMessage);
        Assert.True(Assert.Single(editor.Permissions).IsSelected);
        await editor.SaveForTestAsync(token);

        storedRole = await ReadRoleAsync();
        Assert.Equal("renamed role", storedRole.Name);
        Assert.Equal(_permissionId, Assert.Single(storedRole.Permissions).Id);
        Assert.Equal(1, navigation.BackCount);

        async Task<RoleEntity> ReadRoleAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            return await database.Roles.Include(role => role.Permissions).SingleAsync(token);
        }
    }

    [Fact]
    public async Task LeavingTheRoleEditorCancelsTheOutstandingPermissionRead()
    {
        var token = TestContext.Current.CancellationToken;
        var editor = new RoleEditor(Factory);
        var navigation = new EditorNavigation();
        var context = navigation.CreateContext(new RoleModel());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _candidateQueries.BeforeRead = (_, cancellationToken) =>
        {
            started.TrySetResult();
            return release.Task.WaitAsync(cancellationToken);
        };

        editor.OnNavigatedTo(context);
        var loading = Assert.IsAssignableFrom<Task>(editor.OptionsLoad);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            editor.BackCommand.Execute();
            Assert.Equal(1, navigation.BackCount);
            editor.OnNavigatedFrom(context);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading.WaitAsync(TimeSpan.FromSeconds(5), token));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Empty(editor.Permissions);
        Assert.Empty(editor.SaveMessage);
        Assert.False(editor.SaveCommand.CanExecute());
        Assert.False(editor.IsLoadingOptions);
        Assert.False(editor.RetryOptionsCommand.CanExecute());
    }

    [Fact]
    public async Task FailedSaveKeepsTheEditedTeamAndAllowsRetry()
    {
        var token = TestContext.Current.CancellationToken;
        var navigation = new EditorNavigation();
        var editor = new TeamEditor(Factory);
        var model = new TeamModel { Id = _teamId, Name = "original team" };
        editor.OnNavigatedTo(navigation.CreateContext(model));
        model.Name = "renamed team";
        _interceptor.BeforeSave = _ => Task.FromException(new DbUpdateException("test write failure"));

        await editor.SaveForTestAsync(token);

        Assert.Equal(0, navigation.BackCount);
        Assert.Same(model, editor.Model);
        Assert.Equal("renamed team", editor.Model.Name);
        Assert.Equal("original team", (await ReadAsync<TeamEntity>(token)).Name);
        Assert.Equal(Resources.ResourceManager.GetString("EditorSaveFailed"), editor.SaveMessage);
        Assert.True(editor.SaveCommand.CanExecute());

        _interceptor.BeforeSave = null;
        await editor.SaveForTestAsync(token);

        Assert.Equal(1, navigation.BackCount);
        Assert.Equal("renamed team", (await ReadAsync<TeamEntity>(token)).Name);
        Assert.Empty(editor.SaveMessage);
    }

    [Fact]
    public async Task FailedPermissionSaveDoesNotWritePartOfTheEdit()
    {
        var token = TestContext.Current.CancellationToken;
        var navigation = new EditorNavigation();
        var editor = new PermissionEditor(Factory);
        var model = new PermissionModel { Id = _permissionId, Name = "original permission", Code = "READ" };
        editor.OnNavigatedTo(navigation.CreateContext(model));
        model.Name = "changed permission";
        model.Code = "WRITE";
        _interceptor.BeforeSave = _ => Task.FromException(new DbUpdateException("test write failure"));

        await editor.SaveForTestAsync(token);

        var permission = await ReadAsync<PermissionEntity>(token);
        Assert.Equal(("original permission", "READ"), (permission.Name, permission.Code));
        Assert.Equal(0, navigation.BackCount);
        Assert.Same(model, editor.Model);
        Assert.Equal(Resources.ResourceManager.GetString("EditorSaveFailed"), editor.SaveMessage);

        _interceptor.BeforeSave = null;
        await editor.SaveForTestAsync(token);

        permission = await ReadAsync<PermissionEntity>(token);
        Assert.Equal(("changed permission", "WRITE"), (permission.Name, permission.Code));
        Assert.Equal(1, navigation.BackCount);
        Assert.Empty(editor.SaveMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionCodesCanBeEditedWithoutLosingExistingValues(bool hasPresets)
    {
        var token = TestContext.Current.CancellationToken;
        var navigation = new EditorNavigation();
        var editor = new PermissionEditor(Factory);
        if (hasPresets) editor.SetPermissionCodes("WRITE", "DELETE");
        var model = new PermissionModel { Id = _permissionId, Name = "original permission", Code = "READ" };
        editor.OnNavigatedTo(navigation.CreateContext(model));

        if (hasPresets)
        {
            Assert.Equal(["WRITE", "DELETE", "READ"], editor.AvailablePermissionCodes);
            Assert.Equal(["WRITE", "DELETE"], editor.PermissionCodes);
        }
        else
        {
            Assert.Null(editor.AvailablePermissionCodes);
            model.Code = "custom.code";
        }
        model.Name = "renamed permission";
        await editor.SaveForTestAsync(token);

        Assert.Empty(editor.SaveMessage);
        Assert.Equal(1, navigation.BackCount);
        var saved = await ReadAsync<PermissionEntity>(token);
        Assert.Equal("renamed permission", saved.Name);
        Assert.Equal(hasPresets ? "READ" : "custom.code", saved.Code);
    }

    [Theory]
    [InlineData("READ", false)]
    [InlineData(null, false)]
    [InlineData("WRITE", true)]
    public async Task SavingAPermissionMergesCompatibleEditsAndReportsCodeConflicts(string? editedCode, bool expectConflict)
    {
        var token = TestContext.Current.CancellationToken;
        var navigation = new EditorNavigation();
        var editor = new PermissionEditor(Factory);
        var model = new PermissionModel { Id = _permissionId, Name = "original permission", Code = "READ" };
        editor.OnNavigatedTo(navigation.CreateContext(model));

        await using (var otherSession = _services.CreateAsyncScope())
        {
            var database = otherSession.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var permission = await database.Permissions.SingleAsync(token);
            permission.Code = null;
            await database.SaveChangesAsync(token);
        }

        model.Name = "renamed permission";
        model.Code = editedCode;
        await editor.SaveForTestAsync(token);

        var stored = await ReadAsync<PermissionEntity>(token);
        Assert.Null(stored.Code);
        if (expectConflict)
        {
            Assert.Equal("original permission", stored.Name);
            Assert.Equal(0, navigation.BackCount);
            Assert.Equal(Resources.ResourceManager.GetString("EditorSaveConflict"), editor.SaveMessage);
            Assert.Equal(("renamed permission", editedCode), (editor.Model.Name, editor.Model.Code));
        }
        else
        {
            Assert.Equal("renamed permission", stored.Name);
            Assert.Equal(1, navigation.BackCount);
            Assert.Empty(editor.SaveMessage);
        }
    }

    [Fact]
    public async Task SavingATeamThatChangedAfterTheEditorReadItPreservesTheOtherEditorsCommit()
    {
        var token = TestContext.Current.CancellationToken;
        var firstNavigation = new EditorNavigation();
        var secondNavigation = new EditorNavigation();
        var first = new TeamEditor(Factory);
        var second = new TeamEditor(Factory);
        first.OnNavigatedTo(firstNavigation.CreateContext(new TeamModel { Id = _teamId, Name = "original team" }));
        second.OnNavigatedTo(secondNavigation.CreateContext(new TeamModel { Id = _teamId, Name = "original team" }));
        first.Model.Name = "first edit";
        second.Model.Name = "second edit";

        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        _interceptor.BeforeSave = saveToken =>
        {
            if (Interlocked.Increment(ref attempts) != 1) return Task.CompletedTask;
            writing.TrySetResult();
            return resume.Task.WaitAsync(saveToken);
        };

        var firstSave = first.SaveForTestAsync(token);
        try
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await second.SaveForTestAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(1, secondNavigation.BackCount);
        }
        finally
        {
            resume.TrySetResult();
            await firstSave.WaitAsync(TimeSpan.FromSeconds(5), token);
            _interceptor.BeforeSave = null;
        }

        Assert.Equal(0, firstNavigation.BackCount);
        Assert.Equal(Resources.ResourceManager.GetString("EditorSaveConflict"), first.SaveMessage);
        Assert.Equal("first edit", first.Model.Name);
        Assert.Equal("second edit", (await ReadAsync<TeamEntity>(token)).Name);
    }

    [Fact]
    public async Task SavingAMissingTeamKeepsTheEditorOpen()
    {
        var token = TestContext.Current.CancellationToken;
        var navigation = new EditorNavigation();
        var editor = new TeamEditor(Factory);
        var model = new TeamModel { Id = Guid.NewGuid(), Name = "missing team" };
        editor.OnNavigatedTo(navigation.CreateContext(model));

        await editor.SaveForTestAsync(token);

        Assert.Equal(0, navigation.BackCount);
        Assert.Same(model, editor.Model);
        Assert.Equal(Resources.ResourceManager.GetString("EditorSaveConflict"), editor.SaveMessage);
        Assert.Equal("original team", (await ReadAsync<TeamEntity>(token)).Name);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ReturningToTheListPreservesHistoryAndCanBeRetried(bool save, bool rejectFirstReturn)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(() => VerifyEditorNavigationAsync(save, rejectFirstReturn, token), token);
    }

    private async Task VerifyEditorNavigationAsync(bool save, bool rejectFirstReturn, CancellationToken token)
    {
        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddDbContext<AccountsDbContext>(options => options.UseSqlite(_anchor.ConnectionString));
        registrations.AddScoped<DbContext, AccountsDbContext>();
        registrations.AddUnitOfWorkFactory();
        using var adaptedContainer = new DryIoc.Container(DryIocContainerExtension.DefaultRules)
            .WithDependencyInjectionAdapter(registrations);
        var container = new DryIocContainerExtension(adaptedContainer);
        var factory = container.Resolve<IUnitOfWorkFactory>();
        using (var unitOfWork = factory.Create())
        {
            Assert.True(await unitOfWork.DbContext.Database.CanConnectAsync(token));
        }
        container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();

        var journal = new RegionNavigationJournal();
        var region = new SingleActiveRegion();
        region.Behaviors.Add(RegionMemberLifetimeBehavior.BehaviorKey, new RegionMemberLifetimeBehavior());
        var loader = new EditorContentLoader(() => new TeamEditor(factory));
        var navigation = new RegionNavigationService(container, loader, journal) { Region = region };
        RegionNavigationFailedEventArgs? navigationFailure = null;
        navigation.NavigationFailed += (_, failure) => navigationFailure = failure;
        region.NavigationService = navigation;
        var listUri = new Uri("List", UriKind.Relative);
        var editorUri = new Uri("Editor", UriKind.Relative);
        var draft = new TeamModel { Name = "entered during editing" };

        Navigate(listUri, new NavigationParameters { { "ListSetting", "preserved" } });
        Navigate(editorUri, new NavigationParameters { { "Model", draft } });
        var editor = Assert.IsType<TeamEditor>(Assert.Single(region.ActiveViews));
        Assert.Same(draft, editor.Model);
        Assert.True(journal.CanGoBack);
        Assert.Null(journal.CurrentEntry);

        if (rejectFirstReturn)
        {
            var requested = new TaskCompletionSource<Action<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmations = 0;
            editor.DeferNavigationConfirmation = continuation =>
            {
                confirmations++;
                requested.TrySetResult(continuation);
            };
            var saving = editor.SaveForTestAsync(token);
            var confirm = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            try
            {
                Assert.False(saving.IsCompleted);
                Assert.True(editor.IsReturning);
                Assert.False(editor.SaveCommand.CanExecute());
                Assert.False(editor.BackCommand.CanExecute());
                Assert.Same(navigation, journal.NavigationTarget);
                editor.BackCommand.Execute();
                Assert.Equal(1, confirmations);
            }
            finally
            {
                confirm(false);
                await saving.WaitAsync(TimeSpan.FromSeconds(5), token);
            }

            Assert.False(editor.IsReturning);
            Assert.False(editor.SaveCommand.CanExecute());
            Assert.True(editor.BackCommand.CanExecute());
            Assert.Same(editor, Assert.Single(region.ActiveViews));
            Assert.True(journal.CanGoBack);
            Assert.False(journal.CanGoForward);
            Assert.NotNull(navigationFailure);
            Assert.Contains(Resources.ResourceManager.GetString("EditorSaved")!, editor.SaveMessage);
            Assert.Contains(Resources.ResourceManager.GetString("EditorBackFailed")!, editor.SaveMessage);
            await editor.SaveForTestAsync(token);

            navigationFailure = null;
            editor.DeferNavigationConfirmation = null;
            editor.BackCommand.Execute();
        }
        else if (save)
        {
            await editor.SaveForTestAsync(token);
        }
        else
        {
            editor.BackCommand.Execute();
        }

        Assert.True(navigationFailure is null, navigationFailure?.Error?.ToString());
        Assert.Empty(editor.SaveMessage);
        Assert.Same(loader.List, Assert.Single(region.ActiveViews));
        Assert.DoesNotContain(editor, region.Views);
        Assert.Equal(listUri, journal.CurrentEntry?.Uri);
        Assert.Equal("preserved", journal.CurrentEntry?.Parameters.GetValue<string>("ListSetting"));
        Assert.False(journal.CanGoForward);
        journal.GoForward();
        Assert.Same(loader.List, Assert.Single(region.ActiveViews));

        await using var scope = _services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.Equal(save ? 1 : 0, await database.Teams.CountAsync(team => team.Name == draft.Name, token));

        Navigate(editorUri, new NavigationParameters { { "Model", new TeamModel() } });
        var freshEditor = Assert.IsType<TeamEditor>(Assert.Single(region.ActiveViews));
        Assert.NotSame(editor, freshEditor);
        Assert.Empty(freshEditor.Model.Name);

        void Navigate(Uri uri, INavigationParameters parameters)
        {
            NavigationResult? result = null;
            navigation.RequestNavigate(uri, response => result = response, parameters);
            Assert.True(result?.Success, result?.Exception?.ToString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedReturnAfterSavingANewRecordDoesNotAllowAnotherInsert(bool throws)
    {
        var token = TestContext.Current.CancellationToken;
        var navigation = new EditorNavigation
        {
            ResultForRequest = context => throws
                ? throw new InvalidOperationException("test return failure")
                : new NavigationResult(context, false),
        };
        var editor = new TeamEditor(Factory);
        var draft = new TeamModel { Name = "new team" };
        var context = navigation.CreateContext(draft);
        editor.OnNavigatedTo(context);

        await editor.SaveForTestAsync(token);

        var savedStatus = Resources.ResourceManager.GetString("EditorSaved");
        Assert.NotNull(savedStatus);
        Assert.StartsWith(savedStatus, editor.SaveMessage);
        Assert.Contains(Resources.ResourceManager.GetString("EditorBackFailed")!, editor.SaveMessage);
        Assert.Equal(1, navigation.BackCount);
        Assert.False(editor.CanEdit);
        Assert.False(editor.SaveCommand.CanExecute());
        Assert.True(editor.BackCommand.CanExecute());
        await editor.SaveForTestAsync(token);

        editor.OnNavigatedTo(context);
        Assert.Equal(savedStatus, editor.SaveMessage);
        Assert.False(editor.SaveCommand.CanExecute());
        await editor.SaveForTestAsync(token);
        Assert.Equal(1, navigation.BackCount);

        navigation.ResultForRequest = null;
        editor.BackCommand.Execute();
        Assert.Equal(2, navigation.BackCount);
        Assert.Empty(editor.SaveMessage);

        await using var scope = _services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.Equal(1, await database.Teams.CountAsync(team => team.Name == draft.Name, token));

        editor.OnNavigatedTo(navigation.CreateContext(new TeamModel()));
        Assert.True(editor.SaveCommand.CanExecute());
    }

    [Fact]
    public async Task PendingSaveBlocksAnotherSaveAndNavigation()
    {
        var token = TestContext.Current.CancellationToken;
        var navigation = new EditorNavigation();
        var editor = new TeamEditor(Factory);
        var model = new TeamModel { Id = _teamId, Name = "original team" };
        var context = navigation.CreateContext(model);
        editor.OnNavigatedTo(context);
        model.Name = "renamed team";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        _interceptor.BeforeSave = cancellationToken =>
        {
            attempts++;
            started.TrySetResult();
            return release.Task.WaitAsync(cancellationToken);
        };

        var saving = editor.SaveForTestAsync(token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.True(editor.IsSaving);
            Assert.False(editor.SaveCommand.CanExecute());
            Assert.False(editor.BackCommand.CanExecute());
            editor.ConfirmNavigationRequest(context, canNavigate => Assert.False(canNavigate));
            await editor.SaveForTestAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(1, attempts);
            Assert.Equal(0, navigation.BackCount);
        }
        finally
        {
            release.TrySetResult();
            await saving;
        }

        Assert.False(editor.IsSaving);
        Assert.Equal(1, navigation.BackCount);
    }

    [Fact]
    public async Task PreCanceledSaveLeavesTheEditorOpen()
    {
        var token = TestContext.Current.CancellationToken;
        var navigation = new EditorNavigation();
        var editor = new TeamEditor(Factory);
        var model = new TeamModel { Id = _teamId, Name = "original team" };
        editor.OnNavigatedTo(navigation.CreateContext(model));
        model.Name = "renamed team";

        await editor.SaveForTestAsync(new CancellationToken(canceled: true));

        Assert.Equal(0, navigation.BackCount);
        Assert.Empty(editor.SaveMessage);
        Assert.Equal("original team", (await ReadAsync<TeamEntity>(token)).Name);
    }

    private IUnitOfWorkFactory Factory => _services.GetRequiredService<IUnitOfWorkFactory>();

    private async Task<TEntity> ReadAsync<TEntity>(CancellationToken token) where TEntity : class
    {
        await using var scope = _services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        return await database.Set<TEntity>().AsNoTracking().SingleAsync(token);
    }

    private sealed class TeamEditor(IUnitOfWorkFactory factory)
        : TeamEditorViewModel(factory, new Mapper(), new RegionManager())
    {
        public Action<Action<bool>>? DeferNavigationConfirmation { get; set; }

        public override void ConfirmNavigationRequest(NavigationContext context, Action<bool> continuation)
        {
            if (DeferNavigationConfirmation is { } defer) defer(continuation);
            else base.ConfirmNavigationRequest(context, continuation);
        }

        public Task SaveForTestAsync(CancellationToken token) => SaveAsync(token);
    }

    private sealed class PermissionEditor(IUnitOfWorkFactory factory)
        : PermissionEditorViewModel(factory, new Mapper(), new RegionManager())
    {
        public void SetPermissionCodes(params string[] codes) => PermissionCodes = [.. codes];

        public Task SaveForTestAsync(CancellationToken token) => SaveAsync(token);
    }

    private sealed class UserEditor(IUnitOfWorkFactory factory)
        : UserEditorViewModel(factory, new Mapper(), new RegionManager())
    {
        public async Task NavigateAsync(NavigationContext context, CancellationToken token)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PropertyChanged += OnPropertyChanged;
            try
            {
                OnNavigatedTo(context);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            finally
            {
                PropertyChanged -= OnPropertyChanged;
            }

            void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(CanEdit) && CanEdit) ready.TrySetResult();
            }
        }

        public Task SaveForTestAsync(CancellationToken token) => SaveAsync(token);
    }

    private sealed class RoleEditor(IUnitOfWorkFactory factory)
        : RoleEditorViewModel(factory, new Mapper(), new RegionManager())
    {
        public Task? OptionsLoad { get; private set; }

        protected override Task LoadOptionsAsync(CancellationToken cancellationToken)
            => OptionsLoad = base.LoadOptionsAsync(cancellationToken);

        public Task SaveForTestAsync(CancellationToken token) => SaveAsync(token);
    }

    private sealed class CandidateQueryInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public Func<string, CancellationToken, Task>? BeforeRead { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            if (BeforeRead is { } beforeRead) await beforeRead(command.CommandText, cancellationToken);
            return result;
        }
    }

    private sealed class SaveInterceptor : SaveChangesInterceptor
    {
        public Func<CancellationToken, Task>? BeforeSave { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (BeforeSave is { } beforeSave) await beforeSave(cancellationToken);
            return result;
        }
    }

    private sealed class EditorContentLoader(Func<TeamEditor> createEditor) : IRegionNavigationContentLoader
    {
        public object List { get; } = new();

        public object LoadContent(IRegion region, NavigationContext navigationContext)
        {
            var view = navigationContext.Uri.OriginalString switch
            {
                "List" => List,
                "Editor" => createEditor(),
                _ => throw new InvalidOperationException("Unexpected editor test route."),
            };
            if (!region.Views.Contains(view)) region.Add(view);
            return view;
        }
    }

    private sealed class EditorNavigation : IRegionNavigationService
    {
        public EditorNavigation()
        {
            Journal = new RegionNavigationJournal { NavigationTarget = this };
            Journal.RecordNavigation(new RegionNavigationJournalEntry { Uri = new Uri("List", UriKind.Relative) }, true);
            Journal.RecordNavigation(new RegionNavigationJournalEntry { Uri = new Uri("Editor", UriKind.Relative) }, true);
        }

        public int BackCount { get; private set; }
        public NavigationContext? LastRequest { get; private set; }
        public Func<NavigationContext, NavigationResult>? ResultForRequest { get; set; }
        public IRegion Region { get; set; } = new Region();
        public IRegionNavigationJournal Journal { get; }
        public event EventHandler<RegionNavigationEventArgs> Navigating { add { } remove { } }
        public event EventHandler<RegionNavigationEventArgs> Navigated { add { } remove { } }
        public event EventHandler<RegionNavigationFailedEventArgs> NavigationFailed { add { } remove { } }

        public NavigationContext CreateContext(object model, bool? teamsEnabled = null)
        {
            var parameters = new NavigationParameters { { "Model", model } };
            if (teamsEnabled is bool enabled) parameters.Add(nameof(UserEditor.TeamsEnable), enabled);
            return new NavigationContext(this, new Uri("Editor", UriKind.Relative), parameters);
        }

        public void RequestNavigate(Uri target, Action<NavigationResult> navigationCallback, INavigationParameters navigationParameters)
        {
            BackCount++;
            LastRequest = new NavigationContext(this, target, navigationParameters);
            navigationCallback(ResultForRequest?.Invoke(LastRequest) ?? new NavigationResult(LastRequest, true));
        }
    }
}
