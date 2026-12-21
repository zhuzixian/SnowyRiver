using Microsoft.EntityFrameworkCore;
using SnowyRiver.Domain.Shared.Entities;
using SnowyRiver.Domain.Shared.Services;
using SnowyRiver.EF.Interceptors;

namespace SnowyRiver.EF.DataAccess.Tests;

public sealed class AuditInterceptorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingUnchangedRowsDoesNotRewriteOwnership(bool useAsyncSave)
    {
        var token = TestContext.Current.CancellationToken;
        var actor = new AuditActor();
        await using var database = CreateDatabase(actor);
        await database.Database.OpenConnectionAsync(token);
        await database.Database.EnsureCreatedAsync(token);
        var row = new AuditRow { Content = "original" };
        database.Rows.Add(row);
        await database.SaveChangesAsync(token);
        var owner = (actor.UserId, actor.TeamId);

        actor.SwitchUser();
        var saved = useAsyncSave ? await database.SaveChangesAsync(token) : database.SaveChanges();

        Assert.Equal(0, saved);
        Assert.Equal(EntityState.Unchanged, database.Entry(row).State);
        var stored = await database.Rows.AsNoTracking().SingleAsync(token);
        Assert.Equal(owner, (stored.UserId, stored.TeamId));
        Assert.Null(stored.LastModificationTime);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavingChangesKeepsOwnershipAndRecordsTheEditor(bool autoDetectChanges)
    {
        var token = TestContext.Current.CancellationToken;
        var actor = new AuditActor();
        await using var database = CreateDatabase(actor);
        await database.Database.OpenConnectionAsync(token);
        await database.Database.EnsureCreatedAsync(token);
        var original = new AuditRow { Content = "original" };
        database.Rows.Add(original);
        await database.SaveChangesAsync(token);
        var owner = (actor.UserId, actor.TeamId);
        var createdAt = original.CreationTime;
        Assert.NotEqual(default, createdAt);

        actor.SwitchUser();
        database.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        original.Content = "edited";
        if (!autoDetectChanges)
        {
            database.Entry(original).Property(row => row.Content).IsModified = true;
        }
        var newRow = new AuditRow { Content = "new" };
        database.Rows.Add(newRow);
        Assert.Equal(2, await database.SaveChangesAsync(token));

        var stored = await database.Rows.AsNoTracking().SingleAsync(row => row.Id == original.Id, token);
        var added = await database.Rows.AsNoTracking().SingleAsync(row => row.Id == newRow.Id, token);
        var editor = (actor.UserId, actor.TeamId);
        Assert.Equal("edited", stored.Content);
        Assert.Equal(owner, (stored.UserId, stored.TeamId));
        Assert.Equal(owner, (stored.CreatorUserId, stored.CreatorTeamId));
        Assert.Equal(createdAt, stored.CreationTime);
        Assert.Equal(editor, (stored.LastModifierUserId, stored.LastModifierTeamId));
        Assert.Equal(editor, (added.UserId, added.TeamId));
        Assert.Equal(editor, (added.CreatorUserId, added.CreatorTeamId));
        Assert.Equal(added.CreationTime, stored.LastModificationTime);
        Assert.Null(added.LastModificationTime);
        Assert.Equal(autoDetectChanges, database.ChangeTracker.AutoDetectChangesEnabled);
    }

    [Fact]
    public async Task DeletingRowsLeavesTheirOwnershipIntact()
    {
        var token = TestContext.Current.CancellationToken;
        var actor = new AuditActor();
        await using var database = CreateDatabase(actor);
        await database.Database.OpenConnectionAsync(token);
        await database.Database.EnsureCreatedAsync(token);
        var row = new AuditRow { Content = "to delete" };
        database.Rows.Add(row);
        await database.SaveChangesAsync(token);
        var owner = (actor.UserId, actor.TeamId);

        actor.SwitchUser();
        database.Rows.Remove(row);
        Assert.Equal(1, await database.SaveChangesAsync(token));

        Assert.Equal(owner, (row.UserId, row.TeamId));
        Assert.Empty(await database.Rows.ToListAsync(token));
    }

    private static AuditDbContext CreateDatabase(AuditActor actor)
        => new(new DbContextOptionsBuilder<AuditDbContext>()
            .UseSqlite("Data Source=:memory:;Pooling=False")
            .AddInterceptors(new AuditInterceptor(actor))
            .Options);

    private sealed class AuditActor : ICurrentUserServices
    {
        public Guid? UserId { get; private set; } = Guid.NewGuid();
        public Guid? TeamId { get; private set; } = Guid.NewGuid();

        public void SwitchUser()
        {
            UserId = Guid.NewGuid();
            TeamId = Guid.NewGuid();
        }
    }

    private sealed class AuditDbContext(DbContextOptions<AuditDbContext> options) : DbContext(options)
    {
        public DbSet<AuditRow> Rows => Set<AuditRow>();
    }

    private sealed class AuditRow : IHasUserId, IHasTeamId, ICreationAudited, IModificationAudited
    {
        public int Id { get; set; }
        public string Content { get; set; } = string.Empty;
        public Guid? UserId { get; set; }
        public Guid? TeamId { get; set; }
        public DateTime CreationTime { get; set; }
        public Guid? CreatorUserId { get; set; }
        public Guid? CreatorTeamId { get; set; }
        public DateTime? LastModificationTime { get; set; }
        public Guid? LastModifierUserId { get; set; }
        public Guid? LastModifierTeamId { get; set; }
    }
}
