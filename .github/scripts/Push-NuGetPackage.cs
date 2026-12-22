#:package NuGet.Protocol@8.0.1
#:package System.Security.Cryptography.Pkcs@11.0.1
#:property IsPackable=false
#:property PublishAot=false

using NuGet.Common;
using NuGet.Configuration;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;

var endpoint = new Uri(args[0]);
var package = args[1];
var timeout = int.Parse(args[2]);
var apiKey = Environment.GetEnvironmentVariable("NUGET_API_KEY");
if (string.IsNullOrEmpty(apiKey))
{
    Console.Error.WriteLine("The NuGet API key is missing.");
    return 1;
}

var packageSource = new PackageSource(endpoint.AbsoluteUri)
{
    AllowInsecureConnections = endpoint.IsLoopback && endpoint.Scheme == Uri.UriSchemeHttp
};
using var transport = new HttpClientHandler { AllowAutoRedirect = false };
var handler = new HttpHandlerResourceV3(transport, transport);
using var source = new HttpSource(packageSource, () => Task.FromResult<HttpHandlerResource>(handler), NullThrottle.Instance)
{
    RetryHandler = new SingleAttemptRetryHandler()
};
var publisher = new PackageUpdateResource(endpoint.AbsoluteUri, source);
try
{
    await publisher.Push([package], symbolSource: string.Empty, timeoutInSecond: timeout, disableBuffering: false,
        getApiKey: _ => apiKey, getSymbolApiKey: _ => string.Empty, noServiceEndpoint: true, skipDuplicate: false,
        symbolPackageUpdateResource: null, allowInsecureConnections: packageSource.AllowInsecureConnections, log: NullLogger.Instance);
    return 0;
}
catch (HttpRequestException exception)
{
    if (exception.StatusCode is { } status)
        Console.WriteLine($"HTTP {(int)status}");
    Console.Error.WriteLine(exception.Message.Replace(apiKey, "***", StringComparison.Ordinal));
    return 1;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("The NuGet push timed out.");
    return 1;
}

// The release journal owns retries. Even an HTTP 5xx can follow a successful upload.
sealed class SingleAttemptRetryHandler : IHttpRetryHandler
{
    private readonly HttpRetryHandler handler = new();

    public Task<HttpResponseMessage> SendAsync(HttpRetryHandlerRequest request, ILogger log, CancellationToken cancellationToken)
        => SendAsync(request, string.Empty, log, cancellationToken);

    public Task<HttpResponseMessage> SendAsync(HttpRetryHandlerRequest request, string source, ILogger log, CancellationToken cancellationToken)
    {
        request.MaxTries = 1;
        return handler.SendAsync(request, source, log, cancellationToken);
    }
}
