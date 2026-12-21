using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;
using System.Text.Json;
using Akavache;
using Akavache.SystemTextJson;
using ReactiveUI.Primitives.Concurrency;
using SnowyRiver.Accounts.Modules.Manager.Models;
using SnowyRiver.Accounts.Modules.Manager.Services;
using RxVoid = ReactiveUI.Primitives.RxVoid;

namespace SnowyRiver.Accounts.Tests;

public class RememberedAccountStoreTests
{
    private const string LegacyKey = "Accounts.RememberMe";
    private const string UserNameKey = LegacyKey + ".UserName";

    [Fact]
    public async Task MigratesOnlyUserNameAndRemovesTheOriginalRecord()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var legacy = JsonSerializer.SerializeToUtf8Bytes(new { UserName = "test-user", Password = "test-password" });
        await cache.Insert(LegacyKey, legacy, typeof(Login)).ToTask(cancellationToken);

        var userName = await RememberedAccountStore.LoadAsync(cache, LegacyKey, true, cancellationToken);

        Assert.Equal("test-user", userName);
        Assert.DoesNotContain(LegacyKey, await cache.GetAllKeys(typeof(Login)).ToList().ToTask(cancellationToken));
        var saved = await cache.Get(UserNameKey, typeof(string)).ToTask(cancellationToken);
        Assert.Equal("test-user", JsonSerializer.Deserialize<string>(saved!));
    }

    [Fact]
    public async Task OptingOutRemovesTheRememberedUserName()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        await RememberedAccountStore.SaveAsync(cache, LegacyKey, "test-user", cancellationToken);

        await RememberedAccountStore.SaveAsync(cache, LegacyKey, null, cancellationToken);

        Assert.DoesNotContain(UserNameKey, await cache.GetAllKeys(typeof(string)).ToList().ToTask(cancellationToken));
        Assert.Null(await RememberedAccountStore.LoadAsync(cache, LegacyKey, true, cancellationToken));
    }

    [Fact]
    public async Task RemovesAnUnreadableLegacyRecord()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        await cache.Insert(LegacyKey, Encoding.UTF8.GetBytes("{invalid-json"), typeof(Login)).ToTask(cancellationToken);

        Assert.Null(await RememberedAccountStore.LoadAsync(cache, LegacyKey, true, cancellationToken));
        Assert.DoesNotContain(LegacyKey, await cache.GetAllKeys(typeof(Login)).ToList().ToTask(cancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedMigrationCanBeRetried(bool cancelWrite)
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var cache = new InterruptibleUserNameCache();
        await cache.InsertObject(LegacyKey, new Login { UserName = "saved-user" }).ToTask(token);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.BeforeUserNameWrite = writeToken =>
        {
            writeStarted.TrySetResult();
            return cancelWrite ? releaseWrite.Task.WaitAsync(writeToken) : Task.FromException(new IOException("Write failed."));
        };

        var migration = RememberedAccountStore.LoadAsync(cache, LegacyKey, true, cancellation.Token);
        try
        {
            await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            if (cancelWrite)
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => migration.WaitAsync(TimeSpan.FromSeconds(3), token));
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => migration.WaitAsync(TimeSpan.FromSeconds(3), token));
            }
        }
        finally
        {
            await cancellation.CancelAsync();
            releaseWrite.TrySetResult();
            cache.BeforeUserNameWrite = null;
        }

        Assert.Contains(LegacyKey, await cache.GetAllKeys(typeof(Login)).ToList().ToTask(token));
        Assert.Equal("saved-user", await RememberedAccountStore.LoadAsync(cache, LegacyKey, true, token));
        Assert.DoesNotContain(LegacyKey, await cache.GetAllKeys(typeof(Login)).ToList().ToTask(token));
    }

    [Fact]
    public async Task FailedSavePreservesThePreviousAccount()
    {
        var token = TestContext.Current.CancellationToken;
        using var cache = new InterruptibleUserNameCache();
        await cache.InsertObject(LegacyKey, new Login { UserName = "prior-user" }).ToTask(token);
        cache.BeforeUserNameWrite = _ => Task.FromException(new IOException("Write failed."));

        await Assert.ThrowsAsync<IOException>(() => RememberedAccountStore.SaveAsync(cache, LegacyKey, "new-user", token));

        cache.BeforeUserNameWrite = null;
        Assert.Equal("prior-user", await RememberedAccountStore.LoadAsync(cache, LegacyKey, true, token));
    }

    private sealed class InterruptibleUserNameCache()
        : InMemoryBlobCacheBase(ImmediateSequencer.Instance, new SystemJsonSerializer()), IBlobCache
    {
        public Func<CancellationToken, Task>? BeforeUserNameWrite { get; set; }

        IObservable<RxVoid> IBlobCache.Insert(string key, byte[] data, Type type) => InsertUserName(key, data, type, null);

        IObservable<RxVoid> IBlobCache.Insert(string key, byte[] data, Type type, DateTimeOffset? absoluteExpiration)
            => InsertUserName(key, data, type, absoluteExpiration);

        private IObservable<RxVoid> InsertUserName(string key, byte[] data, Type type, DateTimeOffset? expiration)
            => key == UserNameKey && BeforeUserNameWrite is { } beforeWrite
                ? Observable.FromAsync(beforeWrite).SelectMany(_ => base.Insert(key, data, type, expiration))
                : base.Insert(key, data, type, expiration);
    }
}
