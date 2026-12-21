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
