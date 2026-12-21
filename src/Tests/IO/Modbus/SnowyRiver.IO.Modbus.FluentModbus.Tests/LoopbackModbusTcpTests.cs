using System.Net;
using System.Net.Sockets;
using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public partial class LoopbackModbusTcpTests
{
    private const int ReadTimeoutMs = 400;

    [Fact]
    public async Task ModbusTcpReconnectDoesNotReplayEarlierRequests()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var connections = new LoopbackConnections();
        var replies = new TcpReplyDelay(deadline.Token);
        using var server = new ModbusTcpServer { RequestValidator = (_, _, _, _) => replies.WaitForRelease() };
        using var transport = new ModbusTcpClient { ReadTimeout = ReadTimeoutMs };
        server.AddUnit(ModbusReconnectRegression.Unit);
        server.Start(connections, leaveOpen: true);
        try
        {
            var options = CreateOptions(connections);
            await ModbusReconnectRegression.VerifyAsync(server, policy =>
                new RetryModbusTcpClient(options, policy, transport) { WriteRetryPolicy = policy },
                replies.DelayNext, deadline.Token, releaseReply: replies.Release);
            Assert.Equal(2 * ModbusReconnectRegression.StageCount, connections.AcceptedCount);
        }
        finally
        {
            replies.Release();
            server.Stop();
        }
    }

    [Fact]
    public async Task RtuOverTcpReconnectDoesNotReplayEarlierRequests()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var connections = new LoopbackConnections();
        var port = new RtuStreamPort(connections);
        using var server = new ModbusRtuServer(ModbusReconnectRegression.Unit);
        using var transport = new ModbusRtuOverTcpClient { ReadTimeout = ReadTimeoutMs };
        server.Start(port);
        try
        {
            var options = CreateOptions(connections);
            await ModbusReconnectRegression.VerifyAsync(server, policy =>
                new RetryModbusRtuOverTcpClient(options, policy, transport) { WriteRetryPolicy = policy },
                port.DropNextReply, deadline.Token);
            Assert.Equal(2 * ModbusReconnectRegression.StageCount, connections.AcceptedCount);
        }
        finally
        {
            server.Stop();
        }
    }

    private static ModbusTcpClientOptions CreateOptions(LoopbackConnections connections) => new()
    {
        RemoteEndpoint = connections.Endpoint,
        Endian = ModbusEndianness.BigEndian
    };

    private sealed class LoopbackConnections : ITcpClientProvider
    {
        private readonly TcpListener _listener;
        private int _acceptedCount;
        private TcpClient? _latestPeer;

        public LoopbackConnections(int port = 0)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public int Port { get; }
        public string Endpoint => new IPEndPoint(IPAddress.Loopback, Port).ToString();
        public int AcceptedCount => Volatile.Read(ref _acceptedCount);

        public Task<TcpClient> AcceptTcpClientAsync() => AcceptTcpClientAsync(CancellationToken.None);

        public async Task<TcpClient> AcceptTcpClientAsync(CancellationToken token)
        {
            var peer = await _listener.AcceptTcpClientAsync(token);
            Volatile.Write(ref _latestPeer, peer);
            Interlocked.Increment(ref _acceptedCount);
            return peer;
        }

        public void ShutdownLatestPeer()
        {
            var peer = Volatile.Read(ref _latestPeer) ?? throw new InvalidOperationException("No peer has connected.");
            peer.Client.Shutdown(SocketShutdown.Both);
        }

        public void StopListening() => _listener.Stop();
        public void Dispose() => StopListening();
    }

    private sealed class TcpReplyDelay(CancellationToken token)
    {
        private TaskCompletionSource? _release;

        public void DelayNext() =>
            Volatile.Write(ref _release, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public void Release() => Interlocked.Exchange(ref _release, null)?.TrySetResult();

        public ModbusExceptionCode WaitForRelease()
        {
            Volatile.Read(ref _release)?.Task.Wait(token);
            return ModbusExceptionCode.OK;
        }
    }

    private sealed class RtuStreamPort(LoopbackConnections connections) : IModbusRtuSerialPort
    {
        private readonly object _gate = new();
        private (TcpClient Client, NetworkStream Stream)? _peer;
        private volatile bool _open;
        private int _dropNextReply;
        private int _allowLateReply;

        public string PortName => connections.Endpoint;
        public bool IsOpen => _open;
        public void Open() => _open = true;
        public void DropNextReply() => Interlocked.Exchange(ref _dropNextReply, 1);
        public void AllowNextLateReply() => Interlocked.Exchange(ref _allowLateReply, 1);

        public void DisconnectBeforeReply()
        {
            DropNextReply();
            lock (_gate)
            {
                _peer?.Client.Dispose();
                _peer = null;
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                _open = false;
                _peer?.Client.Dispose();
                _peer = null;
            }
        }

        public int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            var peer = await GetPeerAsync(token);
            try
            {
                var read = await peer.Stream.ReadAsync(buffer.AsMemory(offset, count), token);
                if (read != 0)
                    return read;
            }
            catch (IOException ex) when (ex.InnerException is SocketException
                { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or
                    SocketError.Shutdown or SocketError.NotConnected })
            {
                // A reset ends this socket just like an orderly shutdown.
            }

            lock (_gate)
            {
                if (ReferenceEquals(_peer?.Client, peer.Client))
                    _peer = null;
                peer.Client.Dispose();
            }

            // FluentModbus resets its RTU frame buffer on a read timeout and starts a new frame.
            throw new TimeoutException("The loopback client closed its RTU stream.");
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            if (Interlocked.Exchange(ref _dropNextReply, 0) != 0)
                return;

            var lateReply = Interlocked.Exchange(ref _allowLateReply, 0) != 0;
            try
            {
                GetStream().Write(buffer, offset, count);
            }
            catch (IOException) when (lateReply)
            {
                // This response belongs to the peer the test already closed.
            }
        }

        public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            Interlocked.Exchange(ref _dropNextReply, 0) == 0
                ? GetStream().WriteAsync(buffer, offset, count, token)
                : Task.CompletedTask;

        private NetworkStream GetStream()
        {
            lock (_gate)
            {
                return _peer?.Stream ?? throw new IOException("No RTU loopback client is connected.");
            }
        }

        private async Task<(TcpClient Client, NetworkStream Stream)> GetPeerAsync(CancellationToken token)
        {
            lock (_gate)
            {
                if (!_open) throw new ObjectDisposedException(nameof(RtuStreamPort));
                if (_peer is { } current) return current;
            }

            var peer = await connections.AcceptTcpClientAsync(token);
            lock (_gate)
            {
                if (_open)
                {
                    var connection = (peer, peer.GetStream());
                    _peer = connection;
                    return connection;
                }
                peer.Dispose();
                throw new ObjectDisposedException(nameof(RtuStreamPort));
            }
        }
    }
}
