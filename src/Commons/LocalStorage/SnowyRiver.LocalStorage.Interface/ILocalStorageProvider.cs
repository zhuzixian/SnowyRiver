namespace SnowyRiver.LocalStorage.Interface;
public interface ILocalStorageProvider
{
    /// <summary>Providers that share a backing store return the same identity for write ordering.</summary>
    object StorageIdentity => this;

    ValueTask<bool> ContainKeyAsync(string key, CancellationToken cancellationToken = default);
    ValueTask<string?> GetItemAsync(string key, CancellationToken cancellationToken = default);
    ValueTask RemoveItemAsync(string key, CancellationToken cancellationToken = default);
    ValueTask SetItemAsync(string key, string data, CancellationToken cancellationToken = default);
}
