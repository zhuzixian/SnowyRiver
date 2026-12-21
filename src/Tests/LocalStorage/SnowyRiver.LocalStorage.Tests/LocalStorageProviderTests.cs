using System.Reactive.Threading.Tasks;
using System.Text;
using Akavache;
using Akavache.Sqlite3;
using Akavache.SystemTextJson;
using SnowyRiver.LocalStorage.Akavache;

namespace SnowyRiver.LocalStorage.Tests;

public sealed class LocalStorageProviderTests
{
    [Fact]
    public async Task EmptyStringIsPresentUntilItIsRemoved()
    {
        var token = TestContext.Current.CancellationToken;
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var provider = new LocalStorageProvider(cache);
        const string key = "empty";

        await provider.SetItemAsync(key, string.Empty, token);
        Assert.True(await provider.ContainKeyAsync(key, token));
        Assert.Equal(string.Empty, await provider.GetItemAsync(key, token));

        await provider.RemoveItemAsync(key, token);
        await provider.RemoveItemAsync(key, token);
        Assert.False(await provider.ContainKeyAsync(key, token));
        Assert.Null(await provider.GetItemAsync(key, token));
    }

    [Fact]
    public async Task LookupAndRemovalOnlyUseTheStringEntry()
    {
        var token = TestContext.Current.CancellationToken;
        using var cache = CreateSqliteCache();
        var provider = new LocalStorageProvider(cache);
        const string key = "other-type";

        await cache.InsertObject(key, 42).ToTask(token);

        Assert.False(await provider.ContainKeyAsync(key, token));
        Assert.Null(await provider.GetItemAsync(key, token));
        await provider.RemoveItemAsync(key, token);
        Assert.Equal(42, await cache.GetObject<int>(key).ToTask(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredEntriesAreMissing(bool useSqlite)
    {
        var token = TestContext.Current.CancellationToken;
        using var cache = useSqlite ? CreateSqliteCache() : new InMemoryBlobCache(new SystemJsonSerializer());
        var provider = new LocalStorageProvider(cache);
        const string key = "expired";

        await cache.InsertObject(key, "old value", DateTimeOffset.UtcNow.AddMinutes(-1)).ToTask(token);

        Assert.False(await provider.ContainKeyAsync(key, token));
        Assert.Null(await provider.GetItemAsync(key, token));
    }

    [Fact]
    public async Task CorruptPayloadIsReportedAsAnErrorWhenRead()
    {
        var token = TestContext.Current.CancellationToken;
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var provider = new LocalStorageProvider(cache);
        const string key = "corrupt";

        await cache.Insert(key, Encoding.UTF8.GetBytes("{invalid-json"), typeof(string)).ToTask(token);

        Assert.True(await provider.ContainKeyAsync(key, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetItemAsync(key, token).AsTask());
    }

    [Fact]
    public async Task PreCanceledOperationsDoNotChangeTheCache()
    {
        var token = TestContext.Current.CancellationToken;
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var provider = new LocalStorageProvider(cache);
        var canceled = new CancellationToken(canceled: true);
        const string key = "unchanged";
        await provider.SetItemAsync(key, "original", token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.ContainKeyAsync(key, canceled).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetItemAsync(key, canceled).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SetItemAsync(key, "new", canceled).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.RemoveItemAsync(key, canceled).AsTask());

        Assert.Equal("original", await provider.GetItemAsync(key, token));
    }

    private static IBlobCache CreateSqliteCache() => new SqliteBlobCache(":memory:", new SystemJsonSerializer());
}
