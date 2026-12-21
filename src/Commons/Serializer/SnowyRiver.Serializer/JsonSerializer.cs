using System.Text.Json;
using SnowyRiver.Serializer.Interfaces;
using System.Text;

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

    public Task<T?> DeserializeAsync<T>(string? data, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T?>(cancellationToken);

        if (string.IsNullOrWhiteSpace(data)) return Task.FromResult<T?>(default);

        try
        {
            var json = data.AsSpan();
            // Unlike the string parser, the previous UTF-8 stream parser accepted a leading BOM.
            if (json[0] == '\uFEFF') json = json[1..];
            T? value;
            try
            {
                value = System.Text.Json.JsonSerializer.Deserialize<T>(json, options);
            }
            catch (ArgumentException error) when (error.InnerException is EncoderFallbackException)
            {
                // Preserve the previous stream path's replacement of unpaired UTF-16 surrogates.
                var utf8 = Encoding.UTF8.GetBytes(data);
                var start = data[0] == '\uFEFF' ? Encoding.UTF8.Preamble.Length : 0;
                value = System.Text.Json.JsonSerializer.Deserialize<T>(utf8.AsSpan(start), options);
            }
            return cancellationToken.IsCancellationRequested
                ? Task.FromCanceled<T?>(cancellationToken) : Task.FromResult(value);
        }
        catch (Exception error)
        {
            return Task.FromException<T?>(error);
        }
    }
}
