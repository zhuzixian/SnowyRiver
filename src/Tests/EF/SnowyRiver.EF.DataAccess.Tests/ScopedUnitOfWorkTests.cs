using System.Data;
using DryIoc.Microsoft.DependencyInjection;
using EntityFrameworkCore.UnitOfWork.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using SnowyRiver.EF.DataAccess.Abstractions;
using SnowyRiver.EF.DataAccess.Extensions;
using InnerUnitOfWork = EntityFrameworkCore.UnitOfWork.UnitOfWork;

namespace SnowyRiver.EF.DataAccess.Tests;

public sealed class ScopedUnitOfWorkTests
{
    [Theory]
    [InlineData(ServiceLifetime.Scoped, false)]
    [InlineData(ServiceLifetime.Transient, false)]
    [InlineData(ServiceLifetime.Scoped, true)]
    [InlineData(ServiceLifetime.Transient, true)]
    public void DisposalReleasesContainerOwnedServicesOnce(ServiceLifetime lifetime, bool useDryIoc)
    {
        IServiceCollection registrations = new ServiceCollection();
        registrations.AddScoped<DbContext>(_ => new DbContext(new DbContextOptionsBuilder().Options));
        CountingUnitOfWork? inner = null;
        registrations.Add(new ServiceDescriptor(typeof(IUnitOfWork), provider =>
            inner = new CountingUnitOfWork(provider.GetRequiredService<DbContext>()), lifetime));
        registrations.AddUnitOfWorkFactory();
        IServiceProvider services = useDryIoc
            ? new DryIoc.Container().WithDependencyInjectionAdapter(registrations)
            : registrations.BuildServiceProvider(validateScopes: true);
        using var providerLifetime = (IDisposable)services;
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        var unitOfWork = factory.Create();

        Assert.NotNull(inner);
        Assert.Same(inner.DbContext, unitOfWork.DbContext);

        unitOfWork.Dispose();
        unitOfWork.Dispose();

        Assert.Equal(1, inner.DisposalCount);
        Assert.Throws<ObjectDisposedException>(() => unitOfWork.DbContext);
    }

    [Fact]
    public void AWrapperDoesNotDisposeAServiceOwnedByTheRootProvider()
    {
        var registrations = new ServiceCollection();
        registrations.AddSingleton<DbContext>(_ => new DbContext(new DbContextOptionsBuilder().Options));
        registrations.AddSingleton<IUnitOfWork, CountingUnitOfWork>();
        registrations.AddUnitOfWorkFactory(ServiceLifetime.Singleton);
        using var services = registrations.BuildServiceProvider(validateScopes: true);
        var inner = Assert.IsType<CountingUnitOfWork>(services.GetRequiredService<IUnitOfWork>());
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();

        using (var first = factory.Create())
        using (var second = factory.Create())
        {
            first.Dispose();
            Assert.Equal(0, inner.DisposalCount);
            Assert.Same(inner.DbContext, second.DbContext);
        }

        Assert.Equal(0, inner.DisposalCount);
        services.Dispose();
        Assert.Equal(1, inner.DisposalCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedResolutionDisposesServicesAlreadyCreatedInTheScope(bool disposalFails)
    {
        var resolutionError = new InvalidOperationException("Test resolution failure");
        var cleanupError = disposalFails ? new IOException("Test disposal failure") : null;
        DisposalTracker? dependency = null;
        var registrations = new ServiceCollection();
        registrations.AddScoped(_ => dependency = new DisposalTracker(cleanupError));
        registrations.AddScoped<IUnitOfWork>(provider =>
        {
            provider.GetRequiredService<DisposalTracker>();
            throw resolutionError;
        });
        registrations.AddUnitOfWorkFactory();
        using var services = registrations.BuildServiceProvider(validateScopes: true);
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();

        if (cleanupError is null)
        {
            var failure = Assert.Throws<InvalidOperationException>(() => factory.Create());
            Assert.Same(resolutionError, failure);
        }
        else
        {
            var failure = Assert.Throws<AggregateException>(() => factory.Create());
            Assert.Equal(new Exception[] { resolutionError, cleanupError }, failure.InnerExceptions);
        }

        Assert.NotNull(dependency);
        Assert.True(dependency.Disposed);
    }

    [Fact]
    public async Task ScopeDisposalRollsBackOutstandingChangesAndLeavesCommittedChanges()
    {
        var token = TestContext.Current.CancellationToken;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"unit-of-work-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString();
        await using var databaseAnchor = new SqliteConnection(connectionString);
        await databaseAnchor.OpenAsync(token);
        var registrations = new ServiceCollection();
        registrations.AddDbContext<TestDbContext>(options => options.UseSqlite(connectionString));
        registrations.AddScoped<DbContext>(provider => provider.GetRequiredService<TestDbContext>());
        registrations.AddUnitOfWorkFactory();
        using var services = registrations.BuildServiceProvider(validateScopes: true);
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();

        using (var abandoned = factory.Create())
        {
            await abandoned.DbContext.Database.EnsureCreatedAsync(token);
            abandoned.BeginTransaction(IsolationLevel.Serializable);
            Assert.Equal(IsolationLevel.Serializable,
                abandoned.DbContext.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel);
            abandoned.DbContext.Add(new TestRow { Id = 1 });
            Assert.Equal(1, await abandoned.SaveChangesAsync(cancellationToken: token));
        }

        using (var committed = factory.Create())
        {
            Assert.Empty(await committed.DbContext.Set<TestRow>().ToListAsync(token));
            await committed.BeginTransactionAsync(IsolationLevel.Serializable, token);
            committed.DbContext.Add(new TestRow { Id = 2 });
            Assert.Equal(1, await committed.SaveChangesAsync(cancellationToken: token));
            await committed.CommitAsync(token);
        }

        using var verification = factory.Create();
        var ids = await verification.DbContext.Set<TestRow>().Select(row => row.Id).ToListAsync(token);
        Assert.Equal(new[] { 2 }, ids);
    }

    [Fact]
    public async Task APreCanceledRepositorySearchCompletesAndAllowsASecondRead()
    {
        var token = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite("Data Source=:memory:;Pooling=False").Options;
        await using var database = new TestDbContext(options);
        await database.Database.OpenConnectionAsync(token);
        await database.Database.EnsureCreatedAsync(token);
        database.AddRange(new TestRow { Id = 1 }, new TestRow { Id = 2 });
        await database.SaveChangesAsync(token);
        using var unitOfWork = new InnerUnitOfWork(database);
        var repository = unitOfWork.Repository<TestRow>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            repository.SearchAsync(row => row.Id > 1, cancellationToken: new CancellationToken(canceled: true))
                .WaitAsync(TimeSpan.FromSeconds(3), token));

        var rows = await repository.SearchAsync(row => row.Id > 1, cancellationToken: token);
        Assert.Equal(2, Assert.Single(rows).Id);
    }

    private sealed class CountingUnitOfWork(DbContext dbContext) : InnerUnitOfWork(dbContext)
    {
        public int DisposalCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposalCount++;
            base.Dispose(disposing);
        }
    }

    private sealed class DisposalTracker(Exception? cleanupError) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            if (cleanupError is not null) throw cleanupError;
        }
    }

    private sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
    {
        public DbSet<TestRow> Rows => Set<TestRow>();
    }

    private sealed class TestRow
    {
        public int Id { get; set; }
    }
}
