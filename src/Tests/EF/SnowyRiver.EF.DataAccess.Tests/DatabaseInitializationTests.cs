using EntityFrameworkCore.UnitOfWork.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SnowyRiver.Domain.Shared.Entities;
using SnowyRiver.EF.DataAccess.Abstractions;
using SnowyRiver.EF.DataAccess.Extensions;
using SnowyRiver.EF.Extensions;

namespace SnowyRiver.EF.DataAccess.Tests;

public sealed class DatabaseInitializationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoftDeletionPreservesExistingFiltersOnTheInheritanceRoot(bool useNamedFilters)
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(token);
        await using var context = useNamedFilters ? new NamedFilterContext(connection) : new FilterContext(connection);
        await context.Database.EnsureCreatedAsync(token);
        context.AddRange(
            new ContentRow { Label = "active", IsVisible = true, IsPublished = true },
            new ContentRow { Label = "hidden", IsPublished = true },
            new ContentRow { Label = "unpublished", IsVisible = true },
            new FeaturedRow { Label = "featured", IsVisible = true, IsPublished = true },
            new FeaturedRow { Label = "deleted", IsVisible = true, IsPublished = true, IsDeleted = true },
            new Article { Label = "base" },
            new ArchivedArticle { Label = "active archive" },
            new ArchivedArticle { Label = "deleted archive", IsDeleted = true });
        await context.SaveChangesAsync(token);

        Assert.Equal(new[] { "active", "featured" }, await context.Set<ContentRow>().OrderBy(row => row.Label)
            .Select(row => row.Label).ToArrayAsync(token));
        Assert.Equal(new[] { "featured" }, await context.Set<FeaturedRow>().Select(row => row.Label).ToArrayAsync(token));
        Assert.Equal(new[] { "active archive", "base" }, await context.Set<Article>().OrderBy(row => row.Label)
            .Select(row => row.Label).ToArrayAsync(token));
    }

    [Theory]
    [InlineData(DatabaseInitializationMode.Migrations)]
    [InlineData(DatabaseInitializationMode.EnsureCreated)]
    public async Task CreatesAndSeedsOnlyAfterTheSelectedSchemaInitializationSucceeds(DatabaseInitializationMode mode)
    {
        var token = TestContext.Current.CancellationToken;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Guid.NewGuid().ToString("N"),
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(token);
        var registrations = new ServiceCollection();
        registrations.AddScoped<DbContext>(_ => new SeedContext(connectionString));
        registrations.AddUnitOfWorkFactory();
        await using var services = registrations.BuildServiceProvider(validateScopes: true);
        var migrator = new SeedMigrator(services.GetRequiredService<IUnitOfWorkFactory>(), mode);

        if (mode == DatabaseInitializationMode.Migrations)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => migrator.MigrateAsync(token));
            Assert.Contains("No migrations are configured", failure.Message);
            Assert.False(migrator.Seeded);
        }
        else
        {
            await migrator.MigrateAsync(token);
            await using var context = new SeedContext(connectionString);
            Assert.Equal("initial", await context.Rows.Select(row => row.Label).SingleAsync(token));
            Assert.True(migrator.Seeded);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory'";
        Assert.Equal(0L, await command.ExecuteScalarAsync(token));
    }

    private class ContentRow : ISoftDelete
    {
        public int Id { get; set; }
        public string Label { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
        public bool IsVisible { get; set; }
        public bool IsPublished { get; set; }
    }

    private sealed class FeaturedRow : ContentRow;

    private class Article
    {
        public int Id { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    private sealed class ArchivedArticle : Article, ISoftDelete
    {
        public bool IsDeleted { get; set; }
    }

    private class FilterContext(SqliteConnection connection, bool useNamedFilters = false) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSqlite(connection);

        protected override void OnModelCreating(ModelBuilder model)
        {
            var content = model.Entity<ContentRow>();
            if (useNamedFilters)
                content.HasQueryFilter("Visible", row => row.IsVisible).HasQueryFilter("Published", row => row.IsPublished);
            else
                content.HasQueryFilter(row => row.IsVisible && row.IsPublished);
            model.Entity<FeaturedRow>();
            model.Entity<Article>();
            model.Entity<ArchivedArticle>();
            model.EnableSoftDeletionGlobalFilter();
            model.EnableSoftDeletionGlobalFilter();
        }
    }

    private sealed class NamedFilterContext(SqliteConnection connection) : FilterContext(connection, useNamedFilters: true);

    private sealed class SeedRow
    {
        public int Id { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    private sealed class SeedContext(string connectionString) : DbContext
    {
        public DbSet<SeedRow> Rows => Set<SeedRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
            => options.UseSqlite(connectionString)
                .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.MigrationsNotFound));
    }

    private sealed class SeedMigrator(IUnitOfWorkFactory factory, DatabaseInitializationMode mode) : DbMigrator(factory, mode)
    {
        public bool Seeded { get; private set; }

        protected override Task SeedDataAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
        {
            Seeded = true;
            unitOfWork.DbContext.Add(new SeedRow { Label = "initial" });
            return Task.CompletedTask;
        }
    }
}
