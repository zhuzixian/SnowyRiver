using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using FluentModbus;
using Polly;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public class RetryModbusTcpClientTests
{
    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", 502)]
    [InlineData("127.0.0.1:0", "127.0.0.1", 0)]
    [InlineData("127.0.0.1:65535", "127.0.0.1", 65535)]
    [InlineData("::1", "::1", 502)]
    [InlineData("[::1]:65535", "::1", 65535)]
    public void ParsesEndpointsWithExplicitOrDefaultPorts(string input, string address, int port)
    {
        Assert.True(IpEndPointHelper.TryParseEndpoint(input, out var endpoint));
        Assert.Equal(new IPEndPoint(IPAddress.Parse(address), port), endpoint);
    }

    [Theory]
    [InlineData("127.0.0.1:65536", false)]
    [InlineData("127.0.0.1:65536", true)]
    [InlineData("[::1]:65536", false)]
    [InlineData("[::1]:65536", true)]
    public void ConnectRejectsAnOutOfRangePortAsAnInvalidEndpoint(string endpoint, bool useRtuOverTcp)
    {
        var options = new ModbusTcpClientOptions { RemoteEndpoint = endpoint };
        var (client, transport) = CreateClient(options, useRtuOverTcp);
        using var transportLifetime = transport;

        Assert.Throws<FormatException>(client.Connect);
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseReleasesTheSocket(bool useRtuOverTcp)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = new ModbusTcpClientOptions { RemoteEndpoint = listener.LocalEndpoint.ToString() };
        var (client, transport) = CreateClient(options, useRtuOverTcp);
        using var transportLifetime = transport;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            client.Connect();
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            Assert.True(client.IsConnected);

            client.Close();
            client.Close();

            Assert.False(client.IsConnected);
            try
            {
                Assert.Equal(0, await peer.Client.ReceiveAsync(new byte[1], SocketFlags.None, deadline.Token));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // A peer reset also completes the read when the connection has been released.
            }
        }
        finally
        {
            client.Close();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectionChangesWaitForAnActiveRequest(bool useRtuOverTcp, bool connect)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = new ModbusTcpClientOptions { RemoteEndpoint = listener.LocalEndpoint.ToString() };
        var (client, transport) = CreateClient(options, useRtuOverTcp);
        using var transportLifetime = transport;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = client.ExecuteAsync(_ =>
        {
            requestStarted.SetResult();
            return finishRequest.Task;
        }, cancellationToken: deadline.Token);
        await requestStarted.Task.WaitAsync(deadline.Token);

        Action changeConnection = connect ? client.Connect : client.Close;
        var change = Task.Run(() =>
        {
            changeStarted.SetResult();
            changeConnection();
        }, deadline.Token);

        try
        {
            await changeStarted.Task.WaitAsync(deadline.Token);
            var observation = Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token);
            Assert.Same(observation, await Task.WhenAny(change, observation));
        }
        finally
        {
            finishRequest.SetResult();
            await request.WaitAsync(deadline.Token);
            await change.WaitAsync(deadline.Token);
            client.Close();
        }
    }

    [Fact]
    public async Task RawCallbackDoesNotResendAWriteWhenTheResponseTimesOut()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var transport = new ModbusTcpClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var reconnects = 0;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ => TimeSpan.Zero, () => reconnects++);
        var options = new ModbusTcpClientOptions
        {
            RemoteEndpoint = listener.LocalEndpoint.ToString(),
            Timeout = TimeSpan.FromMilliseconds(300)
        };
        var client = new RetryModbusTcpClient(options, policy, transport);
        client.Connect();
        try
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            var sent = client.ExecuteAsync(ct => transport.WriteSingleRegisterAsync(1, 12, (ushort)42, ct),
                cancellationToken: token);
            var request = new byte[12];
            await peer.GetStream().ReadExactlyAsync(request, token);
            Assert.Equal((byte)ModbusFunctionCode.WriteSingleRegister, request[7]);

            await Assert.ThrowsAsync<TimeoutException>(() => sent.WaitAsync(token));
            Assert.Equal(0, reconnects);
            Assert.Equal(0, peer.Available);
        }
        finally
        {
            client.Close();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseCancelsCallbacksAndPendingRequestsAndTheClientCanReconnect(bool useRtuOverTcp)
    {
        var timeline = new ModbusTestTimeline(useRtuOverTcp);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var (client, transport) = CreateClient(
            new ModbusTcpClientOptions { RemoteEndpoint = listener.LocalEndpoint.ToString() }, useRtuOverTcp);
        using var transportLifetime = transport;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var token = caller.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connect();
        using var firstPeer = await listener.AcceptTcpClientAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
        timeline.Mark("fixture: initial connection accepted");
        var callback = client.ExecuteAsync(ct =>
        {
            started.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, cancellationToken: token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            timeline.Mark("client: close requested with callback pending");
            await Task.Run(client.Close, token).WaitAsync(TimeSpan.FromSeconds(5), token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callback);
            timeline.Mark($"client: callback canceled and close returned, connected={client.IsConnected}");
            Assert.False(client.IsConnected);

            timeline.Mark("client: reconnect started");
            client.Connect();
            using var secondPeer = await listener.AcceptTcpClientAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            timeline.Mark("fixture: reconnected socket accepted");
            var stream = secondPeer.GetStream();
            var write = client.WriteSingleRegisterAsync(1, 12, (ushort)42, token);
            var frame = new byte[useRtuOverTcp ? 8 : 12];
            await stream.ReadExactlyAsync(frame, token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            timeline.Mark("fixture: pending write received, acknowledgment withheld");
            var queued = client.WriteSingleRegisterAsync(1, 13, (ushort)43, token);
            Assert.False(queued.IsCompleted);

            timeline.Mark("client: concurrent closes started with one write sent and one queued");
            await Task.WhenAll(Task.Run(client.Close, token), Task.Run(client.Close, token))
                .WaitAsync(TimeSpan.FromSeconds(5), token);
            timeline.Mark($"client: concurrent closes returned, connected={client.IsConnected}");
            await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => write.WaitAsync(TimeSpan.FromSeconds(5), token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5), token));
            timeline.Mark("client: unconfirmed write and canceled queued write verified");
            Assert.False(client.IsConnected);
            Assert.Equal(0, secondPeer.Available);

            client.Connect();
            using var replacement = await listener.AcceptTcpClientAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            timeline.Mark("fixture: replacement connection accepted after concurrent closes");
            var replacementStream = replacement.GetStream();
            var fresh = client.WriteSingleRegisterAsync(1, 14, (ushort)44, token);
            await replacementStream.ReadExactlyAsync(frame, token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(14, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(useRtuOverTcp ? 2 : 8)));
            await replacementStream.WriteAsync(frame, token);
            timeline.Mark("fixture: fresh write acknowledgment sent");
            await fresh.WaitAsync(TimeSpan.FromSeconds(5), token);
            timeline.Mark("client: fresh write acknowledged after reconnect");
        }
        finally
        {
            await caller.CancelAsync();
            client.Close();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationDistinguishesQueuedWritesFromDispatchedWrites(bool useRtuOverTcp)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var (client, transport) = CreateClient(
            new ModbusTcpClientOptions { RemoteEndpoint = listener.LocalEndpoint.ToString() }, useRtuOverTcp);
        using var transportLifetime = transport;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;

        client.Connect();
        try
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            using var inFlightCancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var inFlight = client.WriteSingleRegisterAsync(1, 12, (ushort)42, inFlightCancel.Token);
            var frame = new byte[useRtuOverTcp ? 8 : 12];
            await stream.ReadExactlyAsync(frame, token);

            using var queuedCancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var queued = client.WriteSingleRegisterAsync(1, 13, (ushort)43, queuedCancel.Token);
            await queuedCancel.CancelAsync();
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(token));
            Assert.Equal(queuedCancel.Token, canceled.CancellationToken);

            await inFlightCancel.CancelAsync();
            await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => inFlight.WaitAsync(token));
            Assert.Equal(0, peer.Available);
        }
        finally
        {
            client.Close();
        }
    }

    [Theory]
    [InlineData("read")]
    [InlineData("connect")]
    [InlineData("close")]
    public async Task CallbackRejectsReentryAndReleasesItsLocks(string operation)
    {
        using var transport = new ModbusTcpClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var options = new ModbusTcpClientOptions { RemoteEndpoint = "127.0.0.1" };
        var client = new RetryModbusTcpClient(options, Policy.Handle<IOException>().RetryAsync(0), transport);
        var attempt = Task.Run(() => client.ExecuteAsync(async ct =>
        {
            await Task.Yield();
            switch (operation)
            {
                case "connect": client.Connect(); break;
                case "close": client.Close(); break;
                default: await client.ReadHoldingRegistersAsync(1, 12, 1, ct); break;
            }
        }, cancellationToken: token), token);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => attempt.WaitAsync(token));
        Assert.Contains("same client", failure.Message);
        await client.ExecuteAsync(_ => Task.CompletedTask, cancellationToken: token);
        client.Close();
    }

    [Fact]
    public async Task RtuOverTcpCanStillSendARequestAfterAConnectionAttemptFails()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var unavailable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var transport = new ModbusRtuOverTcpClient();
        var options = new ModbusTcpClientOptions { RemoteEndpoint = listener.LocalEndpoint.ToString() };
        var client = new RetryModbusRtuOverTcpClient(options, Policy.Handle<IOException>().RetryAsync(0), transport);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            client.Connect();
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            options.RemoteEndpoint = unavailable.LocalEndPoint!.ToString();
            transport.ConnectTimeout = 5000;

            var failure = Assert.Throws<SocketException>(client.Connect);
            Assert.Equal(SocketError.ConnectionRefused, failure.SocketErrorCode);

            await client.WriteSingleCoilAsync(0, 0, true, deadline.Token);
            var request = new byte[8];
            await peer.GetStream().ReadExactlyAsync(request, deadline.Token);
            Assert.Equal((byte)ModbusFunctionCode.WriteSingleCoil, request[1]);
        }
        finally
        {
            client.Close();
        }
    }

    private static (RetryModbusTcpClientBase Client, IDisposable Transport) CreateClient(
        ModbusTcpClientOptions options, bool useRtuOverTcp)
    {
        var retryPolicy = Policy.Handle<IOException>().RetryAsync(0);
        if (useRtuOverTcp)
        {
            var transport = new ModbusRtuOverTcpClient();
            return (new RetryModbusRtuOverTcpClient(options, retryPolicy, transport), transport);
        }

        var tcpTransport = new ModbusTcpClient();
        return (new RetryModbusTcpClient(options, retryPolicy, tcpTransport), tcpTransport);
    }
}
