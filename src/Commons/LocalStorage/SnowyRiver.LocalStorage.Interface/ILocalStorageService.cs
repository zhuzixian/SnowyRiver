namespace SnowyRiver.LocalStorage.Interface;

public interface ILocalStorageService
{
    ValueTask<T?> GetItemAsync<T>(string key, CancellationToken cancellationToken = default);

    async ValueTask<T?> GetItemOrDefaultAsync<T>(string key, T? defaultValue, CancellationToken cancellationToken = default)
    {
        T? value;
        try
        {
            value = await GetItemAsync<T>(key, cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            return defaultValue;
        }

        if (value is null) return defaultValue;

        // Existing implementations may return the CLR default for a missing value-type entry.
        if (EqualityComparer<T?>.Default.Equals(value, default) && !await ContainKeyAsync(key, cancellationToken))
            return defaultValue;

        return value;
    }

    ValueTask<string?> GetItemAsStringAsync(string key, CancellationToken cancellationToken = default);
    ValueTask RemoveItemAsync(string key, CancellationToken cancellationToken = default);
    ValueTask<bool> ContainKeyAsync(string key, CancellationToken cancellationToken = default);
    ValueTask SetItemAsync<T>(string key, T data, CancellationToken cancellationToken = default);
    ValueTask SetItemAsStringAsync(string key, string data, CancellationToken cancellationToken = default);
}
