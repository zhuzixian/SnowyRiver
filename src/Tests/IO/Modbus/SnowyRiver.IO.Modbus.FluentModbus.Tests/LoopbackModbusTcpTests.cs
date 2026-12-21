using System.Diagnostics;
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
            await StopLoopbackServerAsync(server, connections);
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
        try
        {
            port.Open();
            var previousRead = port.ReadAsync(new byte[1], 0, 1, deadline.Token);
            Assert.False(previousRead.IsCompleted);
            port.Close();
            server.Start(port);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                previousRead.WaitAsync(TimeSpan.FromSeconds(2), deadline.Token));

            var options = CreateOptions(connections);
            await ModbusReconnectRegression.VerifyAsync(server, policy =>
                new RetryModbusRtuOverTcpClient(options, policy, transport) { WriteRetryPolicy = policy },
                port.DropNextReply, deadline.Token);
            Assert.Equal(2 * ModbusReconnectRegression.StageCount, connections.AcceptedCount);
        }
        finally
        {
            await StopLoopbackServerAsync(server, connections);
        }
    }

    private static async Task StopLoopbackServerAsync(ModbusServer server, LoopbackConnections connections)
    {
        var output = TestContext.Current.TestOutputHelper;
        var stop = Stopwatch.StartNew();
        output?.WriteLine("Modbus fixture teardown: server stop started");
        if (server is not ModbusTcpServer tcpServer)
        {
            server.Stop();
            output?.WriteLine(FormattableString.Invariant($"Modbus fixture teardown: RTU server stopped after {stop.Elapsed.TotalMilliseconds:F1} ms"));
            return;
        }

        connections.Dispose();
        output?.WriteLine("Modbus fixture teardown: listener and peers closed, waiting for TCP handlers");
        var cleanup = Stopwatch.StartNew();
        while (cleanup.Elapsed < TimeSpan.FromSeconds(5))
        {
            // FluentModbus removes disconnected handlers under this lock. Stop enumerates
            // without taking it, and can wait for a handler that needs it to finish a reply.
            if (Monitor.TryEnter(tcpServer.Lock))
            {
                try
                {
                    if (tcpServer.ConnectionCount == 0)
                    {
                        tcpServer.Stop();
                        output?.WriteLine(FormattableString.Invariant($"Modbus fixture teardown: TCP handlers drained and server stopped after {stop.Elapsed.TotalMilliseconds:F1} ms"));
                        return;
                    }
                }
                finally
                {
                    Monitor.Exit(tcpServer.Lock);
                }
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The Modbus TCP loopback server still had connection handlers during teardown.");
    }

    private static ModbusTcpClientOptions CreateOptions(LoopbackConnections connections) => new()
    {
        RemoteEndpoint = connections.Endpoint,
        Endian = ModbusEndianness.BigEndian
    };

    private sealed class LoopbackConnections : ITcpClientProvider
    {
        private readonly object _gate = new();
        private readonly TcpListener _listener;
        private readonly List<TcpClient> _peers = [];
        private bool _listening = true;
        private int _acceptedCount;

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
            lock (_gate)
            {
                if (_listening)
                {
                    _peers.Add(peer);
                    Interlocked.Increment(ref _acceptedCount);
                    return peer;
                }
            }

            peer.Dispose();
            throw new ObjectDisposedException(nameof(LoopbackConnections));
        }

        public void ShutdownLatestPeer()
        {
            TcpClient peer;
            lock (_gate)
                peer = _peers.Count > 0 ? _peers[^1] : throw new InvalidOperationException("No peer has connected.");
            peer.Client.Shutdown(SocketShutdown.Both);
        }

        public void StopListening()
        {
            lock (_gate)
            {
                if (!_listening) return;
                _listening = false;
                _listener.Stop();
            }
        }

        public void Dispose()
        {
            StopListening();
            lock (_gate)
            {
                foreach (var peer in _peers)
                    peer.Dispose();
                _peers.Clear();
            }
        }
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
        private CancellationTokenSource? _portLifetime;
        private int _dropNextReply;
        private int _allowLateReply;

        public string PortName => connections.Endpoint;
        public bool IsOpen
        {
            get { lock (_gate) return _portLifetime is not null; }
        }

        public void Open()
        {
            lock (_gate) _portLifetime ??= new CancellationTokenSource();
        }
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
            CancellationTokenSource? lifetime;
            TcpClient? peer;
            lock (_gate)
            {
                lifetime = _portLifetime;
                _portLifetime = null;
                peer = _peer?.Client;
                _peer = null;
                Interlocked.Exchange(ref _dropNextReply, 0);
                Interlocked.Exchange(ref _allowLateReply, 0);
            }

            using (lifetime)
            {
                try { lifetime?.Cancel(); }
                finally { peer?.Dispose(); }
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
            CancellationTokenSource lifetime;
            CancellationTokenSource accept;
            lock (_gate)
            {
                lifetime = _portLifetime ?? throw new ObjectDisposedException(nameof(RtuStreamPort));
                if (_peer is { } current) return current;
                accept = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            }

            using (accept)
            {
                var peer = await connections.AcceptTcpClientAsync(accept.Token);
                try
                {
                    lock (_gate)
                    {
                        accept.Token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(_portLifetime, lifetime))
                            throw new ObjectDisposedException(nameof(RtuStreamPort));

                        var connection = (peer, peer.GetStream());
                        _peer = connection;
                        return connection;
                    }
                }
                catch
                {
                    peer.Dispose();
                    throw;
                }
            }
        }
    }
}
