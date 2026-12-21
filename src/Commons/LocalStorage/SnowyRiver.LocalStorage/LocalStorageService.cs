using SnowyRiver.LocalStorage.Interface;
using SnowyRiver.Serializer.Interfaces;

namespace SnowyRiver.LocalStorage;
public class LocalStorageService(IJsonSerializer jsonSerializer, ILocalStorageProvider storageProvider):ILocalStorageService
{
    internal object StorageIdentity => storageProvider.StorageIdentity;

    public async ValueTask<T?> GetItemAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        var text = await storageProvider.GetItemAsync(key, cancellationToken);
        return await jsonSerializer.DeserializeAsync<T>(text, cancellationToken);
    }

    public async ValueTask<T?> GetItemOrDefaultAsync<T>(string key, T? defaultValue, CancellationToken cancellationToken = default)
    {
        var text = await GetItemAsStringAsync(key, cancellationToken);
        if (text is null) return defaultValue;

        return await jsonSerializer.DeserializeAsync<T>(text, cancellationToken) ?? defaultValue;
    }

    public async ValueTask<string?> GetItemAsStringAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            return await storageProvider.GetItemAsync(key, cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    public ValueTask RemoveItemAsync(string key, CancellationToken cancellationToken = default)
        => RunOrderedAsync(key, () => RemoveExistingItemAsync(key, cancellationToken), cancellationToken);

    private async ValueTask RemoveExistingItemAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await storageProvider.RemoveItemAsync(key, cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            // 删除已不存在的条目视为成功。
        }
    }

    public ValueTask<bool> ContainKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        return storageProvider.ContainKeyAsync(key, cancellationToken);
    }

    public ValueTask SetItemAsync<T>(string key, T data, CancellationToken cancellationToken = default)
        => RunOrderedAsync(key, () => SerializeItemAsync(data, cancellationToken), cancellationToken);

    public ValueTask SetItemAsStringAsync(string key, string data, CancellationToken cancellationToken = default)
        => RunOrderedAsync(key, () => Task.FromResult(data), cancellationToken);

    internal async Task<string> SerializeItemAsync<T>(T data, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = jsonSerializer.SerializeAsync(data, cancellationToken);
        try
        {
            return await snapshot.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Preparing a snapshot cannot write to storage, so a canceled save can release its queue slot.
            _ = snapshot.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    internal ValueTask WriteSerializedItemAsync(string key, string data, CancellationToken cancellationToken) =>
        storageProvider.SetItemAsync(key, data, cancellationToken);

    private ValueTask RunOrderedAsync(string key, Func<Task<string>> prepare, CancellationToken token) =>
        RunOrderedAsync(key, prepare, data => WriteSerializedItemAsync(key, data, token), token);

    private ValueTask RunOrderedAsync(string key, Func<ValueTask> operation, CancellationToken token) =>
        RunOrderedAsync(key, () => Task.FromResult(false), _ => operation(), token);

    private async ValueTask RunOrderedAsync<T>(string key, Func<Task<T>> prepare, Func<T, ValueTask> apply,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var reservation = LocalStorageSaveQueue.For(this).ReserveWrite(key);
        var data = await prepare();
        await reservation.Previous.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await apply(data);
    }
}
