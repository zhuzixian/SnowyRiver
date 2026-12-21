using EntityFrameworkCore.UnitOfWork.Interfaces;
using Microsoft.EntityFrameworkCore;
using SnowyRiver.EF.DataAccess.Abstractions;

namespace SnowyRiver.EF.DataAccess;

public class DbMigrator(IUnitOfWorkFactory unitOfWorkFactory, DatabaseInitializationMode initializationMode) : IDbMigrator
{
    public DbMigrator(IUnitOfWorkFactory unitOfWorkFactory)
        : this(unitOfWorkFactory, DatabaseInitializationMode.Migrations)
    {
    }

    public virtual async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var unitOfWork = unitOfWorkFactory.Create();
        var dbContext = unitOfWork.DbContext;
        await PrepareForMigrateAsync(unitOfWork, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        switch (initializationMode)
        {
            case DatabaseInitializationMode.Migrations:
                if (!dbContext.Database.GetMigrations().Any())
                    throw new InvalidOperationException($"No migrations are configured for {dbContext.GetType().Name}.");
                await dbContext.Database.MigrateAsync(cancellationToken);
                break;
            case DatabaseInitializationMode.EnsureCreated:
                await dbContext.Database.EnsureCreatedAsync(cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(initializationMode));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await SeedDataAsync(unitOfWork, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    protected virtual async Task PrepareForMigrateAsync(IUnitOfWork unitOfWork,
        CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
    }

    protected virtual async Task SeedDataAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
    }
}

public enum DatabaseInitializationMode
{
    /// <summary>Applies the configured EF Core migrations.</summary>
    Migrations,

    /// <summary>Creates a database managed directly by the model.</summary>
    EnsureCreated
}
