using System.Data.Common;
using System.Transactions;
using EntityFrameworkCore.Repository.Interfaces;
using EntityFrameworkCore.UnitOfWork.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using IsolationLevel = System.Data.IsolationLevel;

namespace SnowyRiver.EF.DataAccess;

public class ScopedUnitOfWork : IUnitOfWork
{
    private IServiceScope? _serviceScope;
    private readonly IUnitOfWork _innerUnitOfWork;

    public ScopedUnitOfWork(IServiceProvider serviceProvider)
    {
        var scope = serviceProvider.CreateScope();
        try
        {
            _innerUnitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            _serviceScope = scope;
        }
        catch (Exception resolutionError)
        {
            try
            {
                scope.Dispose();
            }
            catch (Exception disposalError)
            {
                throw new AggregateException("Could not resolve the unit of work or dispose its scope.",
                    resolutionError, disposalError);
            }

            throw;
        }
    }

    private IUnitOfWork InnerUnitOfWork
    {
        get
        {
            ObjectDisposedException.ThrowIf(_serviceScope is null, this);
            return _innerUnitOfWork;
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _serviceScope, null)?.Dispose();
    }

    public T CustomRepository<T>() where T : class => InnerUnitOfWork.CustomRepository<T>();
    public IRepository<T> Repository<T>() where T : class => InnerUnitOfWork.Repository<T>();
    public bool HasTransaction() => InnerUnitOfWork.HasTransaction();
    public bool HasChanges() => InnerUnitOfWork.HasChanges();

    public int SaveChanges(bool acceptAllChangesOnSuccess = true, bool ensureAutoHistory = false)
        => InnerUnitOfWork.SaveChanges(acceptAllChangesOnSuccess, ensureAutoHistory);

    public void DiscardChanges() => InnerUnitOfWork.DiscardChanges();

    public IExecutionStrategy CreateExecutionStrategy() => InnerUnitOfWork.CreateExecutionStrategy();

    public void UseTransaction(DbTransaction transaction, Guid? transactionId = null)
        => InnerUnitOfWork.UseTransaction(transaction, transactionId);

    public void EnlistTransaction(Transaction transaction)
        => InnerUnitOfWork.EnlistTransaction(transaction);

    public Transaction GetEnlistedTransaction()
        => InnerUnitOfWork.GetEnlistedTransaction();

    public void BeginTransaction(IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
        => InnerUnitOfWork.BeginTransaction(isolationLevel);

    public void Commit() => InnerUnitOfWork.Commit();

    public void Rollback() => InnerUnitOfWork.Rollback();

    public int ExecuteSqlCommand(string sql, params object[] parameters) 
        => InnerUnitOfWork.ExecuteSqlCommand(sql, parameters);

    public IList<T> FromSql<T>(string sql, params object[] parameters) where T : class
        => InnerUnitOfWork.FromSql<T>(sql, parameters);

    public void ChangeDatabase(string database)
        => InnerUnitOfWork.ChangeDatabase(database);

    public void TrackGraph(object rootEntity, Action<EntityEntryGraphNode> callback)
        => InnerUnitOfWork.TrackGraph(rootEntity, callback);

    public void TrackGraph<TState>(object rootEntity, TState state, Func<EntityEntryGraphNode<TState>, bool> callback)
        => InnerUnitOfWork.TrackGraph(rootEntity, state, callback);

    public Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess = true, bool ensureAutoHistory = false,
        CancellationToken cancellationToken = new())
        => InnerUnitOfWork.SaveChangesAsync(acceptAllChangesOnSuccess, ensureAutoHistory, cancellationToken);

    public Task UseTransactionAsync(DbTransaction transaction, Guid? transactionId = null,
        CancellationToken cancellationToken = new())
        => InnerUnitOfWork.UseTransactionAsync(transaction, transactionId, cancellationToken);

    public Task BeginTransactionAsync(IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken cancellationToken = new())
        => InnerUnitOfWork.BeginTransactionAsync(isolationLevel, cancellationToken);

    public Task CommitAsync(CancellationToken cancellationToken = new())
        => InnerUnitOfWork.CommitAsync(cancellationToken);

    public Task RollbackAsync(CancellationToken cancellationToken = new())
        => InnerUnitOfWork.RollbackAsync(cancellationToken);

    public Task<IList<T>> FromSqlAsync<T>(string sql, IEnumerable<object>? parameters = null,
        CancellationToken cancellationToken = new()) where T : class
        => InnerUnitOfWork.FromSqlAsync<T>(sql, parameters, cancellationToken);

    public Task<int> ExecuteSqlCommandAsync(string sql, IEnumerable<object>? parameters = null,
        CancellationToken cancellationToken = new())
        => InnerUnitOfWork.ExecuteSqlCommandAsync(sql, parameters, cancellationToken);

    public DbContext DbContext => InnerUnitOfWork.DbContext;

    public TimeSpan? Timeout
    {
        get => InnerUnitOfWork.Timeout;
        set => InnerUnitOfWork.Timeout = value;
    }
}
