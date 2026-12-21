using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SnowyRiver.Accounts.Domain.Entities;
using SnowyRiver.Accounts.EntityFramework;
using SnowyRiver.Accounts.EntityFramework.Interceptors;
using SnowyRiver.Domain.Shared.Services;

namespace SnowyRiver.Accounts.Tests;

public sealed class AccountsAuditTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsAndHistoriesShareTheActorAndTimeForEachSave(bool useAsyncSave)
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        await connection.OpenAsync(token);

        var owner = (UserId: Guid.NewGuid(), TeamId: Guid.NewGuid());
        var editor = (UserId: Guid.NewGuid(), TeamId: Guid.NewGuid());
        await using (var setup = new AuditAccountsDbContext(new DbContextOptionsBuilder().UseSqlite(connection).Options))
        {
            await setup.Database.EnsureCreatedAsync(token);
            setup.Users.AddRange(CreateUser(owner.UserId, "owner"), CreateUser(editor.UserId, "editor"));
            setup.Teams.AddRange(CreateTeam(owner.TeamId, "owner team"), CreateTeam(editor.TeamId, "editor team"));
            await setup.SaveChangesAsync(token);
        }

        var actor = new ChangingAuditActor();
        actor.Reset(owner, editor);
        var interceptor = new AuditInterceptor<User, Role, Team, Permission, UserHistory, RoleHistory, TeamHistory, PermissionHistory>(actor);
        await using var database = new AuditAccountsDbContext(new DbContextOptionsBuilder()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options);

        var role = new Role { Id = Guid.NewGuid(), Name = "initial role" };
        var permission = new Permission { Id = Guid.NewGuid(), Name = "permission", Code = "TEST" };
        database.Roles.Add(role);
        database.Permissions.Add(permission);
        await SaveAsync();

        Assert.Equal(1, actor.UserReads);
        Assert.Equal(1, actor.TeamReads);
        var roleHistory = await database.RoleHistories.AsNoTracking().SingleAsync(token);
        var permissionHistory = await database.PermissionHistories.AsNoTracking().SingleAsync(token);
        Assert.Equal(owner, (role.CreatorUserId, role.CreatorTeamId));
        Assert.Equal(owner, (permission.CreatorUserId, permission.CreatorTeamId));
        AssertHistory(roleHistory, owner, role.CreationTime);
        AssertHistory(permissionHistory, owner, permission.CreationTime);
        Assert.Equal(role.CreationTime, permission.CreationTime);

        actor.Reset(editor, owner);
        role.Name = "renamed role";
        await SaveAsync();

        Assert.Equal(1, actor.UserReads);
        Assert.Equal(1, actor.TeamReads);
        var editHistory = await database.RoleHistories.AsNoTracking().SingleAsync(row => row.Action == "Modified", token);
        var storedRole = await database.Roles.AsNoTracking().SingleAsync(token);
        Assert.Equal(owner, (storedRole.CreatorUserId, storedRole.CreatorTeamId));
        Assert.Equal(editor, (storedRole.LastModifierUserId, storedRole.LastModifierTeamId));
        AssertHistory(editHistory, editor, storedRole.LastModificationTime!.Value);

        Task<int> SaveAsync() => useAsyncSave ? database.SaveChangesAsync(token) : Task.FromResult(database.SaveChanges());
    }

    private static void AssertHistory<TEntity>(AccountEntityHistory<TEntity, User, Team> history,
        (Guid? UserId, Guid? TeamId) actor, DateTime timestamp)
        where TEntity : SnowyRiver.Domain.Shared.Entities.IEntity<Guid>
    {
        Assert.Equal(actor, (history.UserId, history.TeamId));
        Assert.Equal(actor, (history.CreatorUserId, history.CreatorTeamId));
        Assert.Equal(actor, (history.LastModifierUserId, history.LastModifierTeamId));
        Assert.Equal(timestamp, history.CreationTime);
    }

    private static User CreateUser(Guid id, string name) => new() { Id = id, Name = name };

    private static Team CreateTeam(Guid id, string name) => new() { Id = id, Name = name };

    private sealed class ChangingAuditActor : ICurrentUserServices
    {
        private (Guid UserId, Guid TeamId) _firstActor;
        private (Guid UserId, Guid TeamId) _otherActor;

        public int UserReads { get; private set; }
        public int TeamReads { get; private set; }

        public Guid? UserId => UserReads++ == 0 ? _firstActor.UserId : _otherActor.UserId;
        public Guid? TeamId => TeamReads++ == 0 ? _firstActor.TeamId : _otherActor.TeamId;

        public void Reset((Guid UserId, Guid TeamId) firstActor, (Guid UserId, Guid TeamId) otherActor)
        {
            _firstActor = firstActor;
            _otherActor = otherActor;
            UserReads = 0;
            TeamReads = 0;
        }
    }

    private sealed class AuditAccountsDbContext(DbContextOptions options) : AccountsDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            // The fixture persists audit metadata independently of the entity snapshot mapping.
            modelBuilder.Entity<RoleHistory>().Ignore(history => history.SnapShot);
            modelBuilder.Entity<PermissionHistory>().Ignore(history => history.SnapShot);
        }
    }
}
