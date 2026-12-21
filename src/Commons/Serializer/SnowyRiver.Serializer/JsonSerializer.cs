using System.Text.Json;
using SnowyRiver.Serializer.Interfaces;

namespace SnowyRiver.Serializer;
public class JsonSerializer(JsonSerializerOptions options) : IJsonSerializer
{
    public Task<string> SerializeAsync<T>(T data, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<string>(cancellationToken);

        try
        {
            var snapshot = System.Text.Json.JsonSerializer.Serialize(data, options);
            return cancellationToken.IsCancellationRequested
                ? Task.FromCanceled<string>(cancellationToken) : Task.FromResult(snapshot);
        }
        catch (Exception error)
        {
            return Task.FromException<string>(error);
        }
    }

    public async Task<T?> DeserializeAsync<T>(string? data, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            return default;
        }

        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(data));
        return await System.Text.Json.JsonSerializer.DeserializeAsync<T>(stream, options, cancellationToken);
    }
}
