using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public partial class LoopbackModbusTcpTests
{
    private const byte FragmentUnit = ModbusReconnectRegression.Unit;
    private const int FragmentTimeoutMs = 350;
    private const ushort FragmentAddress = 180;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DelayedFragmentsHonorIdleAndWholeRequestTimeouts(bool rtuOverTcp, bool limitWholeRequest)
    {
        const ushort firstValue = 0x179D;
        const ushort retryValue = 0x6BE1;
        const int idleTimeoutMs = 1000;
        var wholeRequestTimeout = limitWholeRequest ? TimeSpan.FromMilliseconds(1250) : Timeout.InfiniteTimeSpan;
        var gap = TimeSpan.FromMilliseconds(360);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        long reconnectStarted = 0;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp, idleTimeoutMs,
            wholeRequestTimeout, () =>
            {
                reconnects++;
                Volatile.Write(ref reconnectStarted, Stopwatch.GetTimestamp());
            });
        using var transport = ownedTransport;

        try
        {
            client.Connect();
            using var peer = await connections.AcceptTcpClientAsync(token);
            peer.NoDelay = true;
            var started = Stopwatch.GetTimestamp();
            var reading = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, FragmentAddress, 1, token);
            var request = await ReadRegisterRequest(peer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters, FragmentAddress, 1, token);
            var reply = MakeRegisterReply(request, rtuOverTcp, firstValue);
            var stream = peer.GetStream();
            await stream.WriteAsync(reply.AsMemory(0, 2), token);
            await Task.Delay(gap, token);
            Assert.False(reading.IsCompleted);
            await stream.WriteAsync(reply.AsMemory(2, 2), token);
            await Task.Delay(gap, token);
            Assert.False(reading.IsCompleted);
            await stream.WriteAsync(reply.AsMemory(4, reply.Length - 5), token);
            var finalGap = limitWholeRequest
                ? wholeRequestTimeout + TimeSpan.FromMilliseconds(120) - Stopwatch.GetElapsedTime(started)
                : gap;
            if (finalGap > TimeSpan.Zero)
                await Task.Delay(finalGap, token);
            Assert.False(reading.IsCompleted);
            try
            {
                await stream.WriteAsync(reply.AsMemory(reply.Length - 1), token);
            }
            catch (IOException ex) when (limitWholeRequest && ex.InnerException is SocketException
                { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown })
            {
                // The last fragment arrives after the overall deadline and may reach a closed socket.
            }

            if (limitWholeRequest)
            {
                using var retryPeer = await connections.AcceptTcpClientAsync(token);
                var waited = Stopwatch.GetElapsedTime(started, Volatile.Read(ref reconnectStarted));
                Assert.True(waited >= wholeRequestTimeout - TimeSpan.FromMilliseconds(40), waited.ToString());
                await AssertPeerSawEof(stream, token);
                request = await ReadRegisterRequest(retryPeer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters,
                    FragmentAddress, 1, token);
                await SendRegisterReplyInFragments(retryPeer, MakeRegisterReply(request, rtuOverTcp, retryValue), reading, token);
                Assert.Equal(retryValue, Assert.Single(await reading.WaitAsync(token)));
                Assert.Equal(2, connections.AcceptedCount);
                Assert.Equal(1, reconnects);
            }
            else
            {
                Assert.Equal(firstValue, Assert.Single(await reading.WaitAsync(token)));
                Assert.Equal(1, connections.AcceptedCount);
                Assert.Equal(0, reconnects);
            }

            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{(rtuOverTcp ? "RTU over TCP" : "Modbus TCP")}, whole-request timeout={wholeRequestTimeout.TotalMilliseconds:F0} ms, " +
                $"fragment gap={gap.TotalMilliseconds:F0} ms, elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms, reconnects={reconnects}");
        }
        finally
        {
            client.Close();
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task IncompleteRepliesRetryReadsAndDoNotReplayWrites(bool rtuOverTcp, bool operationTimeout, bool sendHalfFrame)
    {
        const ushort oldReadValue = 0x8391;
        const ushort readValue = 0x126B;
        const ushort writeValue = 0x91D4;
        const ushort freshAddress = FragmentAddress + 1;
        const ushort freshValue = 0x4C25;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var readTimeout = operationTimeout ? Timeout.Infinite : FragmentTimeoutMs;
        var wholeRequestTimeout = operationTimeout ? TimeSpan.FromMilliseconds(FragmentTimeoutMs) : Timeout.InfiniteTimeSpan;
        var reconnects = 0;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp, readTimeout,
            wholeRequestTimeout, () => reconnects++);
        using var transport = ownedTransport;

        try
        {
            client.Connect();
            using var silentReadPeer = await connections.AcceptTcpClientAsync(token);
            var silentReadStream = silentReadPeer.GetStream();
            var readStarted = Stopwatch.GetTimestamp();
            var reading = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, FragmentAddress, 1, token);
            var request = await ReadRegisterRequest(silentReadPeer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters,
                FragmentAddress, 1, token);
            if (sendHalfFrame)
            {
                var incomplete = MakeRegisterReply(request, rtuOverTcp, oldReadValue);
                await silentReadStream.WriteAsync(incomplete.AsMemory(0, incomplete.Length / 2), token);
            }

            using var readRetryPeer = await connections.AcceptTcpClientAsync(token);
            var readRetryStream = readRetryPeer.GetStream();
            var readWait = Stopwatch.GetElapsedTime(readStarted);
            Assert.True(readWait >= TimeSpan.FromMilliseconds(FragmentTimeoutMs - 40), readWait.ToString());
            request = await ReadRegisterRequest(readRetryPeer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters,
                FragmentAddress, 1, token);
            await SendRegisterReplyInFragments(readRetryPeer, MakeRegisterReply(request, rtuOverTcp, readValue), reading, token);
            Assert.Equal(readValue, Assert.Single(await reading.WaitAsync(token)));
            Assert.Equal(1, reconnects);
            await AssertPeerSawEof(silentReadStream, token);

            var writing = client.WriteSingleRegisterAsync(FragmentUnit, FragmentAddress, writeValue, token);
            var appliedValue = await ApplyRegisterWrite(readRetryPeer, rtuOverTcp, FragmentAddress, writeValue, sendHalfFrame, token);
            var failure = await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => writing.WaitAsync(token));
            Assert.IsType<TimeoutException>(failure.InnerException);
            Assert.Equal(1, reconnects);
            await AssertPeerSawEof(readRetryStream, token);

            var readingBack = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, FragmentAddress, 1, token);
            using var recoveredPeer = await connections.AcceptTcpClientAsync(token);
            request = await ReadRegisterRequest(recoveredPeer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters,
                FragmentAddress, 1, token);
            await SendRegisterReplyInFragments(recoveredPeer, MakeRegisterReply(request, rtuOverTcp, appliedValue), readingBack, token);
            Assert.Equal(writeValue, Assert.Single(await readingBack.WaitAsync(token)));

            var freshWrite = client.WriteSingleRegisterAsync(FragmentUnit, freshAddress, freshValue, token);
            var freshRequest = await ReadRegisterRequest(recoveredPeer, rtuOverTcp,
                ModbusFunctionCode.WriteSingleRegister, freshAddress, freshValue, token);
            var freshAppliedValue = BinaryPrimitives.ReadUInt16BigEndian(freshRequest.AsSpan(ProtocolOffset(rtuOverTcp) + 4));
            await SendRegisterReplyInFragments(recoveredPeer, freshRequest, freshWrite, token);
            await freshWrite.WaitAsync(token);

            var freshRead = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, freshAddress, 1, token);
            using var freshReadPeer = rtuOverTcp ? await connections.AcceptTcpClientAsync(token) : null;
            var freshResponsePeer = freshReadPeer ?? recoveredPeer;
            request = await ReadRegisterRequest(freshResponsePeer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters, freshAddress, 1, token);
            await SendRegisterReplyInFragments(freshResponsePeer, MakeRegisterReply(request, rtuOverTcp, freshAppliedValue), freshRead, token);
            Assert.Equal(freshValue, Assert.Single(await freshRead.WaitAsync(token)));
            Assert.Equal(rtuOverTcp ? 4 : 3, connections.AcceptedCount);
            Assert.Equal(2, reconnects);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{(rtuOverTcp ? "RTU over TCP" : "Modbus TCP")}, timeout={(operationTimeout ? "operation" : "transport")}, " +
                $"fault={(sendHalfFrame ? "half frame" : "silence")}: read retry after {readWait.TotalMilliseconds:F1} ms, " +
                $"reconnects={reconnects}, unknown writes=1, fresh register readback=0x{freshValue:X4}");
        }
        finally
        {
            client.Close();
        }
    }

    private static (RetryModbusTcpClientBase Client, IDisposable Transport) CreatePartialReplyClient(
        LoopbackConnections connections, bool rtuOverTcp, int readTimeout, TimeSpan operationTimeout, Action onReconnect,
        int? reconnectReadTimeout = null)
    {
        var options = CreateOptions(connections);
        options.Timeout = operationTimeout;
        RetryModbusTcpClientBase client = null!;
        Action? configureReconnect = null;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ => TimeSpan.Zero, () =>
        {
            onReconnect();
            configureReconnect?.Invoke();
            client.Connect();
        });
        if (rtuOverTcp)
        {
            var transport = new ModbusRtuOverTcpClient { ReadTimeout = readTimeout };
            if (reconnectReadTimeout is { } timeout)
                configureReconnect = () => transport.ReadTimeout = timeout;
            client = new RetryModbusRtuOverTcpClient(options, policy, transport);
            return (client, transport);
        }

        var tcpTransport = new ModbusTcpClient { ReadTimeout = readTimeout };
        if (reconnectReadTimeout is { } tcpTimeout)
            configureReconnect = () => tcpTransport.ReadTimeout = tcpTimeout;
        client = new RetryModbusTcpClient(options, policy, tcpTransport);
        return (client, tcpTransport);
    }

    private static int ProtocolOffset(bool rtuOverTcp) => rtuOverTcp ? 0 : 6;

    private static async Task<byte[]> ReadRegisterRequest(TcpClient peer, bool rtuOverTcp, ModbusFunctionCode function,
        ushort address, ushort word, CancellationToken token)
    {
        var offset = ProtocolOffset(rtuOverTcp);
        var bytes = new byte[rtuOverTcp ? 8 : 12];
        await peer.GetStream().ReadExactlyAsync(bytes, token);
        Assert.Equal(FragmentUnit, bytes[offset]);
        Assert.Equal((byte)function, bytes[offset + 1]);
        Assert.Equal(address, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 2)));
        Assert.Equal(word, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 4)));
        if (rtuOverTcp)
        {
            Assert.Equal(ModbusCrc(bytes.AsSpan(0, bytes.Length - 2)), BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6)));
        }
        else
        {
            Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2)));
            Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4)));
        }
        return bytes;
    }

    private static byte[] MakeRegisterReply(byte[] request, bool rtuOverTcp, ushort value)
    {
        var offset = ProtocolOffset(rtuOverTcp);
        var reply = new byte[rtuOverTcp ? 7 : 11];
        request.AsSpan(0, offset + 2).CopyTo(reply);
        reply[offset + 2] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(offset + 3), value);
        if (rtuOverTcp)
            BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(5), ModbusCrc(reply.AsSpan(0, 5)));
        else
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4), 5);
        return reply;
    }

    private static async Task<ushort> ApplyRegisterWrite(TcpClient peer, bool rtuOverTcp, ushort address,
        ushort value, bool sendHalfFrame, CancellationToken token)
    {
        var request = await ReadRegisterRequest(peer, rtuOverTcp, ModbusFunctionCode.WriteSingleRegister, address, value, token);
        var appliedValue = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(ProtocolOffset(rtuOverTcp) + 4));
        if (sendHalfFrame)
            await peer.GetStream().WriteAsync(request.AsMemory(0, request.Length - 1), token);
        return appliedValue;
    }

    private static async Task SendRegisterReplyInFragments(TcpClient peer, byte[] reply, Task pending, CancellationToken token)
    {
        peer.NoDelay = true;
        var stream = peer.GetStream();
        await stream.WriteAsync(reply.AsMemory(0, 2), token);
        await Task.Delay(40, token);
        Assert.False(pending.IsCompleted);
        await stream.WriteAsync(reply.AsMemory(2, reply.Length - 3), token);
        await Task.Delay(40, token);
        Assert.False(pending.IsCompleted);
        await stream.WriteAsync(reply.AsMemory(reply.Length - 1), token);
    }

    private static async Task AssertPeerSawEof(NetworkStream stream, CancellationToken token)
    {
        try
        {
            var bytes = new byte[1];
            Assert.Equal(0, await stream.ReadAsync(bytes.AsMemory(), token));
        }
        catch (IOException ex) when (ex.InnerException is SocketException
            { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NotConnected })
        {
            // Closing a timed-out socket may be observed by its peer as a reset.
        }
    }

    private static ushort ModbusCrc(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFF;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1;
        }
        return (ushort)crc;
    }
}
