using FluentModbus;
using Polly.Retry;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace SnowyRiver.Modbus.FluentModbus;

public abstract class RetryModbusTcpClientBase(
    ModbusTcpClientOptions options, 
    AsyncRetryPolicy retryPolicy,
    ModbusClient modbusClient)
    :RetryModbusClient(options, modbusClient, retryPolicy)
{
    private TcpClient? _tcpClient;
    private ValidatingModbusTcpStream? _responseStream;
    private Func<CancellationToken, Task>? _refreshTransport;

    internal Func<TcpClient, IPEndPoint, CancellationToken, ValueTask> ConnectSocketAsync { get; init; } =
        static (client, endpoint, token) => client.ConnectAsync(endpoint, token);

    private protected override bool InterruptTransportOnClose => true;

    private protected override bool DelayReconnectUntilRetry => true;

    private protected virtual bool NeedsEndOfStreamDetection => false;

    private protected override async Task<TResult> ExecuteTransportAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation, CancellationToken token, Action? onSend)
    {
        try
        {
            return await ExecuteOnCurrentSocketAsync(operation, token, onSend).ConfigureAwait(false);
        }
        catch (ValidatingModbusTcpStream.ConnectionRefreshRequiredException) when (_refreshTransport is { } refreshTransport)
        {
            // The adapter requests a replacement before it writes any bytes of this request.
            token.ThrowIfCancellationRequested();
            await refreshTransport(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return await ExecuteOnCurrentSocketAsync(operation, token, onSend).ConfigureAwait(false);
        }
    }

    private async Task<TResult> ExecuteOnCurrentSocketAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation, CancellationToken token, Action? onSend)
    {
        var socket = _tcpClient?.Client;
        using var stopMonitoring = NeedsEndOfStreamDetection && socket is not null
            ? new CancellationTokenSource()
            : null;
        var monitor = stopMonitoring is null ? Task.CompletedTask : MonitorEndOfStreamAsync(socket!, stopMonitoring.Token);
        var responseStream = _responseStream;
        if (responseStream is not null) responseStream.OnSend = onSend;
        try
        {
            return await operation(token).ConfigureAwait(false);
        }
        catch (ModbusException ex) when (_responseStream?.AmbiguousRtuWriteException == true)
        {
            throw new ModbusWriteOutcomeUnknownException(ex);
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException && socket is not null &&
            (!socket.Connected || (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)))
        {
            // FluentModbus TCP reports a zero-byte read as an InvalidOperationException.
            throw new EndOfStreamException("The Modbus peer closed the TCP connection.", ex);
        }
        finally
        {
            if (responseStream is not null) responseStream.OnSend = null;
            if (stopMonitoring is not null)
            {
                await stopMonitoring.CancelAsync().ConfigureAwait(false);
                await monitor.ConfigureAwait(false);
            }
        }
    }

    private static async Task MonitorEndOfStreamAsync(Socket socket, CancellationToken token)
    {
        try
        {
            // FluentModbus RTU over TCP keeps reading after EOF.
            while (true)
            {
                await Task.Delay(20, token).ConfigureAwait(false);
                if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0 && IsEndOfStream(socket))
                {
                    socket.Dispose();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
            // The transport was already closed by cancellation or its read timeout.
        }
        catch (SocketException)
        {
            if (!token.IsCancellationRequested)
                socket.Dispose();
        }
    }

    private static bool IsEndOfStream(Socket socket)
    {
        // A pending async peek can interfere with the protocol's receive on Windows.
        // A nonblocking peek distinguishes EOF from data just consumed by that receive.
        var wasBlocking = socket.Blocking;
        socket.Blocking = false;
        try
        {
            Span<byte> buffer = stackalloc byte[1];
            var length = socket.Receive(buffer, SocketFlags.Peek, out var error);
            if (error == SocketError.WouldBlock)
                return false;
            if (error != SocketError.Success)
                throw new SocketException((int)error);
            return length == 0;
        }
        finally
        {
            socket.Blocking = wasBlocking;
        }
    }

    public override void Connect()
    {
        var configuredEndpoint = options.RemoteEndpoint;
        IPEndPoint? endPoint;
        if (string.IsNullOrWhiteSpace(configuredEndpoint))
        {
            endPoint = new IPEndPoint(IPAddress.Loopback, IpEndPointHelper.DefaultPort);
        }
        else if (!IpEndPointHelper.TryParseEndpoint(configuredEndpoint, out endPoint))
        {
            throw new FormatException("An invalid IPEndPoint was specified.");
        }

        Connect(endPoint, options.Endian);
    }


    protected abstract void Connect(IPEndPoint remoteEndpoint, ModbusEndianness endianness);

    protected TcpClient CreateTcpClient(int connectTimeout, IPEndPoint remoteEndpoint)
    {
        ThrowIfInsideCallback();
        using var connectionLock = AsyncLocker.Lock(ReconnectCancellationToken);
        ThrowIfReconnectCanceled();
        var newClient = OpenTcpClientAsync(TimeSpan.FromMilliseconds(connectTimeout), remoteEndpoint, ReconnectCancellationToken)
            .GetAwaiter().GetResult();
        ReplaceTcpClient(newClient);
        MarkConnectionOpen();
        return newClient;
    }

    private protected void ConnectTcpClient(int connectTimeout, IPEndPoint remoteEndpoint,
        (int Read, int Write) ioTimeouts, Action disconnect, Func<TcpClient, ValidatingModbusTcpStream> initialize,
        bool retryPortCollision = false)
    {
        ThrowIfInsideCallback();
        using var connectionLock = AsyncLocker.Lock(ReconnectCancellationToken);
        ThrowIfReconnectCanceled();
        var timeout = TimeSpan.FromMilliseconds(connectTimeout);
        ConnectTcpClientUnderLockAsync(timeout, remoteEndpoint, ioTimeouts, disconnect, initialize, ReconnectCancellationToken)
            .GetAwaiter().GetResult();
        _refreshTransport = token =>
        {
            ReplaceTcpClient(null);
            return ConnectTcpClientUnderLockAsync(timeout, remoteEndpoint, ioTimeouts, disconnect, initialize, token, retryPortCollision);
        };
    }

    private async Task ConnectTcpClientUnderLockAsync(TimeSpan timeout, IPEndPoint remoteEndpoint,
        (int Read, int Write) ioTimeouts, Action disconnect, Func<TcpClient, ValidatingModbusTcpStream> initialize,
        CancellationToken token, bool retryPortCollision = false)
    {
        // Keep the current protocol state available until the new socket has connected.
        var started = retryPortCollision ? Stopwatch.GetTimestamp() : 0;
        TcpClient newClient;
        try
        {
            newClient = await OpenTcpClientAsync(timeout, remoteEndpoint, token, ioTimeouts).ConfigureAwait(false);
        }
        catch (SocketException ex) when (retryPortCollision && ex.SocketErrorCode is
            SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable)
        {
            // A rejected local endpoint has carried no Modbus request. Let Windows select another port once.
            token.ThrowIfCancellationRequested();
            var remaining = timeout;
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                remaining -= Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    throw;
            }
            newClient = await OpenTcpClientAsync(remaining, remoteEndpoint, token, ioTimeouts).ConfigureAwait(false);
        }
        try
        {
            disconnect();
            _responseStream = initialize(newClient);
        }
        catch
        {
            try
            {
                DisconnectTcpClient(disconnect);
            }
            finally
            {
                newClient.Dispose();
            }

            throw;
        }

        ReplaceTcpClient(newClient);
        MarkConnectionOpen();
    }

    private async Task<TcpClient> OpenTcpClientAsync(TimeSpan timeout, IPEndPoint remoteEndpoint, CancellationToken token,
        (int Read, int Write)? ioTimeouts = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, Timeout.InfiniteTimeSpan);
        token.ThrowIfCancellationRequested();
        var newClient = new TcpClient();

        try
        {
            await ConnectSocketAsync(newClient, remoteEndpoint, token).AsTask().WaitAsync(timeout, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ThrowIfReconnectCanceled();
            if (ioTimeouts is { } timeouts)
            {
                // FluentModbus applies these settings only to sockets it opens itself.
                var stream = newClient.GetStream();
                stream.ReadTimeout = timeouts.Read;
                stream.WriteTimeout = timeouts.Write;
            }
            return newClient;
        }
        catch (TimeoutException ex)
        {
            newClient.Dispose();
            throw new TimeoutException(
                $"Failed to connect to the Modbus server at {remoteEndpoint} within {timeout.TotalMilliseconds} milliseconds.", ex);
        }
        catch
        {
            newClient.Dispose();
            throw;
        }
    }

    public override void Close() => CloseConnection(() => ReplaceTcpClient(null));

    private protected void CloseTcpClient(Action disconnect)
    {
        CloseConnection(() =>
        {
            _refreshTransport = null;
            DisconnectTcpClient(disconnect);
        });
    }

    private void DisconnectTcpClient(Action disconnect)
    {
        try
        {
            disconnect();
        }
        finally
        {
            _responseStream = null;
            ReplaceTcpClient(null);
        }
    }

    private void ReplaceTcpClient(TcpClient? newClient)
    {
        var oldClient = _tcpClient;
        _tcpClient = newClient;
        oldClient?.Dispose();
    }
}
