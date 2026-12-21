using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;
using System.Net.Sockets;

namespace SnowyRiver.Modbus.FluentModbus;

public static class ModbusRetryPolicies
{
    public static AsyncRetryPolicy CreateWithReconnect(
        int retryCount,
        Func<int, TimeSpan> sleepDurationProvider,
        Action reconnect,
        ILogger? logger = null)
    {
        return Policy
            .Handle<Exception>(IsRetryableTransportException)
            .WaitAndRetryAsync(
                retryCount,
                sleepDurationProvider,
                onRetry: (ex, _, attempt, context) =>
                {
                    var request = context as RequestContext;
                    request?.ThrowIfCancellationRequested();
                    if (request is { DelayReconnectUntilRetry: true })
                    {
                        // Polly invokes onRetry before the wait. The next attempt runs after it.
                        request.ReconnectBeforeAttempt = Reconnect;
                    }
                    else
                    {
                        Reconnect();
                    }

                    void Reconnect()
                    {
                        request?.ThrowIfCancellationRequested();
                        logger?.LogWarning(ex,
                            "Modbus operation failed (attempt {Attempt}). Reconnecting before retry...", attempt);
                        request?.ThrowIfCancellationRequested();

                        try { reconnect(); }
                        catch (Exception rex)
                        {
                            request?.ThrowIfCancellationRequested();
                            logger?.LogError(rex, "Reconnect before retry failed.");
                            if (request is { DelayReconnectUntilRetry: true })
                                throw;
                        }
                    }
                });
    }

    internal static bool IsRetryableTransportException(Exception exception) =>
        exception is TimeoutException or ObjectDisposedException or IOException or SocketException;

    // Polly's legacy retry callback receives the context but does not receive the execution token.
    internal sealed class RequestContext(CancellationToken cancellationToken, CancellationToken connectionToken,
        bool delayReconnectUntilRetry) : Context
    {
        public CancellationToken CancellationToken => cancellationToken;
        public bool DelayReconnectUntilRetry => delayReconnectUntilRetry;
        public Action? ReconnectBeforeAttempt { private get; set; }

        public void ReconnectIfScheduled()
        {
            var reconnect = ReconnectBeforeAttempt;
            ReconnectBeforeAttempt = null;
            reconnect?.Invoke();
        }

        public void ThrowIfCancellationRequested()
        {
            cancellationToken.ThrowIfCancellationRequested();
            connectionToken.ThrowIfCancellationRequested();
        }
    }
}
