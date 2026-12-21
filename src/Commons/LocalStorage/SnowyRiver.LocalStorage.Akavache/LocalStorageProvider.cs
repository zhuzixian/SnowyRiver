using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Akavache;
using SnowyRiver.LocalStorage.Interface;

namespace SnowyRiver.LocalStorage.Akavache;
public class LocalStorageProvider : ILocalStorageProvider
{
    private readonly IBlobCache? _cache;

    public LocalStorageProvider()
    {
    }

    internal LocalStorageProvider(IBlobCache cache)
    {
        _cache = cache;
    }

    private IBlobCache Cache => _cache ?? CacheDatabase.LocalMachine;

    public object StorageIdentity => Cache;

    public async ValueTask<bool> ContainKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var data = await Cache.Get(key, typeof(string))
            .Catch<byte[]?, KeyNotFoundException>(_ => Observable.Return<byte[]?>(null))
            .ToTask(cancellationToken).ConfigureAwait(false);
        return data is not null;
    }

    public async ValueTask<string?> GetItemAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Cache.GetObject<string>(key)
            .Catch<string?, KeyNotFoundException>(_ => Observable.Return<string?>(null))
            .ToTask(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RemoveItemAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Cache.InvalidateObject<string>(key).ToTask().ConfigureAwait(false);
    }

    public async ValueTask SetItemAsync(string key, string data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Once a mutation is submitted, keep its queue slot until the backend reports completion.
        await Cache.InsertObject(key, data).ToTask().ConfigureAwait(false);
    }
}
