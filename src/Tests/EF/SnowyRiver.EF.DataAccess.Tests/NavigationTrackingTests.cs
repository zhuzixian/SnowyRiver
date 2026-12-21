using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Collections.ObjectModel;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using SnowyRiver.EF.DataAccess.Extensions;
using UnitOfWork = EntityFrameworkCore.UnitOfWork.UnitOfWork;

namespace SnowyRiver.EF.DataAccess.Tests;

public sealed class NavigationTrackingTests
{
    [Fact]
    public async Task FailedCollectionReplacementPreservesTheGraphForRetry()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        var project = await database.Projects.SingleAsync(token);
        var existing = CreateTask(project);
        var trackedCheck = existing.Checks[0];
        trackedCheck.Id = 123;
        database.WorkItems.Add(existing);
        await database.SaveChangesAsync(token);
        using var unitOfWork = new UnitOfWork(database);

        var next = new WorkItem { Id = 51, Project = project, Name = "new item" };
        var reference = new WorkItemCheck { Id = trackedCheck.Id, WorkItem = next };
        next.Checks.Add(reference);
        next.Checks.FailNextInsert = true;

        await Assert.ThrowsAsync<IOException>(() => unitOfWork.AddAsync(next, token));
        Assert.Same(reference, Assert.Single(next.Checks));
        Assert.Same(trackedCheck, Assert.Single(existing.Checks));
        Assert.False(database.ChangeTracker.HasChanges());

        await unitOfWork.AddAsync(next, token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);
        Assert.Same(trackedCheck, Assert.Single(next.Checks));
        Assert.Equal(2, await database.WorkItems.CountAsync(token));
        Assert.Equal(1, await database.WorkItems.SelectMany(item => item.Checks).CountAsync(token));
    }

    [Fact]
    public async Task ConcurrentIndependentUnitsCanRetryCanceledAndFailedTransactions()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var workers = Enumerable.Range(0, 4)
            .Select(index => Task.Run(() => VerifyTransactionRetries(index, token), token))
            .ToArray();
        await Task.WhenAll(workers).WaitAsync(token);
    }

    private static async Task VerifyTransactionRetries(int worker, CancellationToken token)
    {
        var injector = new FailSecondInsert();
        await using var database = new GraphDbContext(new DbContextOptionsBuilder<GraphDbContext>()
            .UseSqlite("Data Source=:memory:;Pooling=False").AddInterceptors(injector).Options);
        await InitializeAsync(database, token);
        using var unitOfWork = new UnitOfWork(database);
        var project = await database.Projects.SingleAsync(token);

        for (var round = 0; round < 6; round++)
        {
            var item = new WorkItem { Id = 200 + round, Project = project, Name = $"item {worker}-{round}" };
            item.Checks.Add(new WorkItemCheck { Id = 300 + round, WorkItem = item });
            await unitOfWork.AddAsync(item, token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var cancelSave = (worker + round) % 2 == 0;
            injector.Arm(cancelSave ? cancel : null);
            if (cancelSave)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unitOfWork.SaveChangesAsync(cancellationToken: cancel.Token));
            else
                await Assert.ThrowsAsync<DbUpdateException>(() => unitOfWork.SaveChangesAsync(cancellationToken: token));

            Assert.Equal(2, injector.InsertsSeen);
            Assert.Equal(round, await database.WorkItems.AsNoTracking().CountAsync(token));
            Assert.True(database.ChangeTracker.HasChanges());
            await unitOfWork.SaveChangesAsync(cancellationToken: token);
            Assert.Equal(round + 1, await database.WorkItems.AsNoTracking().CountAsync(token));
            Assert.Equal(round + 1, await database.WorkItems.SelectMany(item => item.Checks).CountAsync(token));
            Assert.False(database.ChangeTracker.HasChanges());
        }
    }

    private sealed class FailSecondInsert : DbCommandInterceptor
    {
        private bool _armed;
        private CancellationTokenSource? _cancel;
        public int InsertsSeen { get; private set; }

        public void Arm(CancellationTokenSource? cancel)
        {
            _armed = true;
            _cancel = cancel;
            InsertsSeen = 0;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (_armed && command.CommandText.Contains("INSERT INTO", StringComparison.Ordinal) && ++InsertsSeen == 2)
            {
                _armed = false;
                _cancel?.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                throw new IOException("Injected failure after the first insert in SaveChanges.");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task CancellationDuringExistenceLookupLeavesTheGraphReadyForRetry()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var interrupt = new CancelNextRead();
        await using var database = new GraphDbContext(new DbContextOptionsBuilder<GraphDbContext>()
            .UseSqlite("Data Source=:memory:;Pooling=False").AddInterceptors(interrupt).Options);
        await InitializeAsync(database, token);
        var tracked = await database.Projects.SingleAsync(token);
        var duplicate = new Project { Id = tracked.Id };
        var item = CreateTask(duplicate);
        item.Checks[0].Id = 123;
        var sibling = new WorkItem { Project = duplicate, Name = "sibling" };
        duplicate.WorkItems.Add(sibling);
        using var unitOfWork = new UnitOfWork(database);

        interrupt.Cancellation = cancellation;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unitOfWork.AddAsync(item, cancellation.Token));
        Assert.Empty(tracked.WorkItems);
        Assert.Same(duplicate, item.Project);
        Assert.Same(duplicate, sibling.Project);
        Assert.False(database.ChangeTracker.HasChanges());

        await unitOfWork.AddAsync(item, token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);
        Assert.Same(tracked, item.Project);
        Assert.Equal(2, await database.WorkItems.CountAsync(token));
    }

    private sealed class CancelNextRead : DbCommandInterceptor
    {
        public CancellationTokenSource? Cancellation { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var pending = Cancellation;
            Cancellation = null;
            pending?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task FailedValueGenerationDoesNotLeavePartOfTheGraphQueuedForSaving()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        var tracked = await database.Projects.SingleAsync(token);
        var duplicate = new Project { Id = tracked.Id };
        var item = CreateTask(duplicate);
        duplicate.Milestones.Add(new Milestone { Name = "new milestone" });
        using var unitOfWork = new UnitOfWork(database);
        database.FailMilestoneGeneration = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.AddAsync(item, token));
        Assert.False(database.ChangeTracker.HasChanges());
        Assert.Same(duplicate, item.Project);
        Assert.Empty(tracked.WorkItems);
        Assert.Single(tracked.Milestones);

        await unitOfWork.AddAsync(item, token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);
        Assert.Single(await database.WorkItems.ToListAsync(token));
        Assert.Equal(2, tracked.Milestones.Count);
    }

    [Fact]
    public async Task OrderedLastUsesTheSuppliedKeyOnSqlite()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        database.Projects.Add(new Project { Id = 2, Name = "last project" });
        database.Projects.Add(new Project { Id = 3, Name = "excluded project" });
        await database.SaveChangesAsync(token);
        using var unitOfWork = new UnitOfWork(database);

        var result = await unitOfWork.Repository<Project>()
            .LastOrDefaultAsync(project => project.Id < 3, project => project.Id, cancellationToken: token);

        Assert.Equal(2, result?.Id);
    }

    [Fact]
    public async Task AttachmentKeepsTheRootAndNewDependentsDetached()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        using var unitOfWork = new UnitOfWork(database);
        var project = new Project { Id = 1 };
        var task = CreateTask(project);

        unitOfWork.AttachNavigationsIfNotDefaultKey(task);

        Assert.Equal(EntityState.Unchanged, database.Entry(project).State);
        Assert.Equal(EntityState.Detached, database.Entry(task).State);
        Assert.Equal(EntityState.Detached, database.Entry(task.Checks[0]).State);
    }

    [Fact]
    public void AttachmentSkipsKeylessRoots()
    {
        using var database = CreateDatabase();
        using var unitOfWork = new UnitOfWork(database);

        unitOfWork.AttachNavigationsIfNotDefaultKey(new QueryRow());

        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Fact]
    public async Task AddInsertsUnassignedDependentsInACyclicGraph()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        using var unitOfWork = new UnitOfWork(database);
        var project = new Project { Id = 1, Name = "detached reference" };
        var task = CreateTask(project);

        await unitOfWork.AddAsync(task, token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);

        var storedTask = await database.WorkItems.AsNoTracking().Include(x => x.Checks).SingleAsync(token);
        Assert.Equal(task.Id, storedTask.Id);
        Assert.Single(storedTask.Checks);
        Assert.Equal("existing project", (await database.Projects.AsNoTracking().SingleAsync(token)).Name);
    }

    [Fact]
    public async Task AddInsertsADependentWithAnAssignedKey()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        using var unitOfWork = new UnitOfWork(database);
        var task = CreateTask(new Project { Id = 1 });
        task.Checks[0].Id = 123;

        await unitOfWork.AddAsync(task, token);
        Assert.Equal(EntityState.Added, database.Entry(task.Checks[0]).State);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);

        var stored = await database.WorkItems.AsNoTracking().Include(item => item.Checks).SingleAsync(token);
        Assert.Equal(123, Assert.Single(stored.Checks).Id);
    }

    [Fact]
    public async Task AddInsertsNewEntitiesReachableThroughAnExistingNavigation()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        using var unitOfWork = new UnitOfWork(database);
        var project = new Project { Id = 1 };
        var task = CreateTask(project);
        project.WorkItems.Add(new WorkItem { Project = project, Name = "related task" });

        await unitOfWork.AddAsync(task, token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);

        var names = await database.WorkItems.AsNoTracking().OrderBy(x => x.Name).Select(x => x.Name).ToListAsync(token);
        Assert.Equal(new[] { "new task", "related task" }, names);
    }

    [Fact]
    public async Task AddReusesTheTrackedPrincipalAndSavesNewDependents()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        var tracked = await database.Projects.SingleAsync(token);
        var duplicate = new Project { Id = tracked.Id, Name = "detached copy" };
        duplicate.Milestones.Add(new Milestone { Id = 10, Name = "detached copy of milestone" });
        duplicate.Milestones.Add(new Milestone { Name = "new milestone" });
        var root = CreateTask(duplicate);
        var related = new WorkItem { Project = duplicate, Name = "related task" };
        duplicate.WorkItems.Add(related);
        using var unitOfWork = new UnitOfWork(database);

        await unitOfWork.AddAsync(root, token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);

        Assert.Same(tracked, root.Project);
        Assert.Same(tracked, related.Project);
        Assert.Equal("existing project", tracked.Name);
        Assert.Equal(["existing milestone", "new milestone"],
            tracked.Milestones.OrderBy(milestone => milestone.Id).Select(milestone => milestone.Name));
        Assert.Equal(2, await database.WorkItems.CountAsync(token));
        Assert.Equal(1, await database.WorkItems.SelectMany(item => item.Checks).CountAsync(token));
    }

    [Fact]
    public async Task AddResolvesTwoDetachedReferencesToTheSameExistingRow()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        var firstReference = new Project { Id = 1 };
        var second = new WorkItem { Name = "related task", Project = new Project { Id = 1 } };
        var first = CreateTask(firstReference);
        firstReference.WorkItems.Add(second);
        using var unitOfWork = new UnitOfWork(database);

        await unitOfWork.AddAsync(first, token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);

        Assert.Same(first.Project, second.Project);
        Assert.Equal(2, await database.WorkItems.CountAsync(token));
        Assert.Equal("existing project", (await database.Projects.AsNoTracking().SingleAsync(token)).Name);
    }

    [Fact]
    public async Task AddTracksOwnedDetailsWithTheirOwner()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        using var unitOfWork = new UnitOfWork(database);
        var project = new Project { Id = 1, Details = new Details { Note = "detached details" } };
        var task = CreateTask(project);
        task.Details = new Details { Note = "new details" };

        await unitOfWork.AddAsync(task, token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);

        var storedProject = await database.Projects.AsNoTracking().SingleAsync(token);
        var storedTask = await database.WorkItems.AsNoTracking().SingleAsync(token);
        Assert.Equal("existing details", storedProject.Details?.Note);
        Assert.Equal("new details", storedTask.Details?.Note);
    }

    [Fact]
    public async Task AddDistinguishesExistingAndNewOwnedCollectionItems()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        using var unitOfWork = new UnitOfWork(database);
        var project = new Project
        {
            Id = 1,
            Milestones =
            {
                new Milestone { Id = 10, Name = "detached milestone" },
                new Milestone { Name = "new milestone" },
                new Milestone { Id = 12, Name = "new milestone with assigned key" },
            },
        };

        await unitOfWork.AddAsync(CreateTask(project), token);
        await unitOfWork.SaveChangesAsync(cancellationToken: token);

        var stored = await database.Projects.AsNoTracking().SingleAsync(token);
        Assert.Equal(new[] { "existing milestone", "new milestone", "new milestone with assigned key" },
            stored.Milestones.OrderBy(milestone => milestone.Id).Select(milestone => milestone.Name));
    }

    [Fact]
    public async Task PreCanceledAddLeavesTheGraphDetached()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = CreateDatabase();
        await InitializeAsync(database, token);
        using var unitOfWork = new UnitOfWork(database);
        var task = CreateTask(new Project { Id = 1 });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            unitOfWork.AddAsync(task, new CancellationToken(canceled: true)).WaitAsync(TimeSpan.FromSeconds(5), token));

        Assert.Empty(database.ChangeTracker.Entries());
    }

    private static WorkItem CreateTask(Project project)
    {
        var item = new WorkItem { Id = 50, Project = project, Name = "new task" };
        item.Checks.Add(new WorkItemCheck { WorkItem = item });
        project.WorkItems.Add(item);
        return item;
    }

    private static GraphDbContext CreateDatabase()
        => new(new DbContextOptionsBuilder<GraphDbContext>()
            .UseSqlite("Data Source=:memory:;Pooling=False")
            .Options);

    private static async Task InitializeAsync(GraphDbContext database, CancellationToken token)
    {
        await database.Database.OpenConnectionAsync(token);
        await database.Database.EnsureCreatedAsync(token);
        database.Projects.Add(new Project
        {
            Id = 1,
            Name = "existing project",
            Details = new Details { Note = "existing details" },
            Milestones = { new Milestone { Id = 10, Name = "existing milestone" } },
        });
        await database.SaveChangesAsync(token);
        database.ChangeTracker.Clear();
    }

    private sealed class GraphDbContext(DbContextOptions<GraphDbContext> options) : DbContext(options)
    {
        public DbSet<Project> Projects => Set<Project>();
        public DbSet<WorkItem> WorkItems => Set<WorkItem>();
        public bool FailMilestoneGeneration { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<QueryRow>().HasNoKey().ToView("QueryRows");
            modelBuilder.Entity<Project>().OwnsOne(project => project.Details);
            modelBuilder.Entity<Project>().OwnsMany(project => project.Milestones, owned =>
            {
                owned.WithOwner().HasForeignKey("ProjectId");
                owned.HasKey("ProjectId", nameof(Milestone.Id));
                owned.Property(milestone => milestone.Id).ValueGeneratedOnAdd().HasValueGenerator<MilestoneIdGenerator>();
            });
            modelBuilder.Entity<WorkItem>().OwnsOne(item => item.Details);
            modelBuilder.Entity<WorkItemCheck>().Property(check => check.Id).ValueGeneratedNever();
        }
    }

    private sealed class Project
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public Details? Details { get; set; }
        public List<Milestone> Milestones { get; } = [];
        public List<WorkItem> WorkItems { get; } = [];
    }

    private sealed class WorkItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public Project Project { get; set; } = null!;
        public Details? Details { get; set; }
        public CheckCollection Checks { get; } = [];
    }

    private sealed class CheckCollection : Collection<WorkItemCheck>
    {
        public bool FailNextInsert { get; set; }

        protected override void InsertItem(int index, WorkItemCheck item)
        {
            if (FailNextInsert)
            {
                FailNextInsert = false;
                throw new IOException("Injected navigation collection insertion failure.");
            }
            base.InsertItem(index, item);
        }
    }

    private sealed class WorkItemCheck
    {
        public int Id { get; set; }
        public WorkItem WorkItem { get; set; } = null!;
    }

    private sealed class Details
    {
        public string Note { get; set; } = string.Empty;
    }

    private sealed class QueryRow
    {
        public int Count { get; set; }
    }

    private sealed class Milestone
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class MilestoneIdGenerator : ValueGenerator<int>
    {
        public override bool GeneratesTemporaryValues => false;
        public override int Next(EntityEntry entry)
        {
            var context = (GraphDbContext)entry.Context;
            if (context.FailMilestoneGeneration)
            {
                context.FailMilestoneGeneration = false;
                throw new InvalidOperationException("Test value generator failure.");
            }

            return 11;
        }
    }
}
