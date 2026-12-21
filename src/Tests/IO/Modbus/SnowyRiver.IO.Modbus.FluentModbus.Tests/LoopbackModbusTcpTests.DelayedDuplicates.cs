using System.IO;
using System.Net.Sockets;
using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public partial class LoopbackModbusTcpTests
{
    private const ushort DuplicateAddress = 240;
    private const ushort DuplicateValue = 0xA63C;
    private const ushort CurrentValue = 0x31D7;

    [Fact]
    public async Task DistinctRtuWriteEchoesShareAConnectionUntilAnEchoWouldRepeat()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp: true, FragmentTimeoutMs,
            Timeout.InfiniteTimeSpan, () => reconnects++);
        using var transport = ownedTransport;
        try
        {
            client.Connect();
            using var first = await connections.AcceptTcpClientAsync(token);
            var firstStream = first.GetStream();
            foreach (var value in new[] { DuplicateValue, CurrentValue })
            {
                var write = client.WriteSingleRegisterAsync(FragmentUnit, DuplicateAddress, value, token);
                var echo = await ReadRegisterRequest(first, true, ModbusFunctionCode.WriteSingleRegister,
                    DuplicateAddress, value, token);
                await firstStream.WriteAsync(echo, token);
                await write.WaitAsync(token);
            }
            Assert.Equal(1, connections.AcceptedCount);

            var repeated = client.WriteSingleRegisterAsync(FragmentUnit, DuplicateAddress, DuplicateValue, token);
            using var replacement = await connections.AcceptTcpClientAsync(token);
            await AssertPeerSawEof(firstStream, token);
            var confirmed = await ReadRegisterRequest(replacement, true, ModbusFunctionCode.WriteSingleRegister,
                DuplicateAddress, DuplicateValue, token);
            await replacement.GetStream().WriteAsync(confirmed, token);
            await repeated.WaitAsync(token);
            var reading = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, DuplicateAddress, 1, token);
            var request = await ReadRegisterRequest(replacement, true, ModbusFunctionCode.ReadHoldingRegisters,
                DuplicateAddress, 1, token);
            await replacement.GetStream().WriteAsync(MakeRegisterReply(request, true, DuplicateValue), token);
            Assert.Equal(DuplicateValue, Assert.Single(await reading.WaitAsync(token)));
            Assert.Equal(2, connections.AcceptedCount);
            Assert.Equal(0, reconnects);
        }
        finally
        {
            client.Close();
        }
    }

    [Fact]
    public async Task RepeatedRtuWriteIsNotSentAgainWhenTheReplacementConnectionLosesItsReply()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp: true, FragmentTimeoutMs,
            Timeout.InfiniteTimeSpan, () => reconnects++);
        using var transport = ownedTransport;
        try
        {
            client.Connect();
            using var oldPeer = await connections.AcceptTcpClientAsync(token);
            var initialWrite = client.WriteSingleRegisterAsync(FragmentUnit, DuplicateAddress, DuplicateValue, token);
            var echo = await ReadRegisterRequest(oldPeer, true, ModbusFunctionCode.WriteSingleRegister,
                DuplicateAddress, DuplicateValue, token);
            await oldPeer.GetStream().WriteAsync(echo, token);
            await initialWrite.WaitAsync(token);

            var repeatedWrite = client.WriteSingleRegisterAsync(FragmentUnit, DuplicateAddress, DuplicateValue, token);
            using (var peer = await connections.AcceptTcpClientAsync(token))
            {
                await ReadRegisterRequest(peer, true, ModbusFunctionCode.WriteSingleRegister,
                    DuplicateAddress, DuplicateValue, token);
                // Finish sending without an acknowledgement and drain the request side to check for extra bytes.
                var stream = peer.GetStream();
                peer.Client.Shutdown(SocketShutdown.Send);
                await AssertPeerSawEof(stream, token);
            }
            await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => repeatedWrite.WaitAsync(token));
            Assert.Equal(0, reconnects);
            Assert.Equal(2, connections.AcceptedCount);

            var read = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, DuplicateAddress, 1, token);
            using var recovered = await connections.AcceptTcpClientAsync(token);
            var request = await ReadRegisterRequest(recovered, true, ModbusFunctionCode.ReadHoldingRegisters,
                DuplicateAddress, 1, token);
            await recovered.GetStream().WriteAsync(MakeRegisterReply(request, true, DuplicateValue), token);
            Assert.Equal(DuplicateValue, Assert.Single(await read.WaitAsync(token)));
            Assert.Equal(1, reconnects);
            Assert.Equal(3, connections.AcceptedCount);
        }
        finally
        {
            client.Close();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusedRtuWriteConnectionDoesNotConfirmAWriteFromAnOlderReply(bool sendAmbiguousException)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp: true, FragmentTimeoutMs,
            Timeout.InfiniteTimeSpan, () => reconnects++);
        using var transport = ownedTransport;
        try
        {
            client.Connect();
            using var peer = await connections.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            var first = client.WriteSingleRegisterAsync(FragmentUnit, DuplicateAddress, DuplicateValue, token);
            var oldEcho = await ReadRegisterRequest(peer, true, ModbusFunctionCode.WriteSingleRegister,
                DuplicateAddress, DuplicateValue, token);
            await stream.WriteAsync(oldEcho, token);
            await first.WaitAsync(token);
            var second = client.WriteSingleRegisterAsync(FragmentUnit, DuplicateAddress, CurrentValue, token);
            await ReadRegisterRequest(peer, true, ModbusFunctionCode.WriteSingleRegister, DuplicateAddress, CurrentValue, token);
            var reply = sendAmbiguousException
                ? MakeExceptionReply(oldEcho, true, ModbusExceptionCode.ServerDeviceBusy)
                : oldEcho;
            await stream.WriteAsync(reply, token);
            var failure = await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => second.WaitAsync(token));
            if (sendAmbiguousException)
                Assert.Equal(ModbusExceptionCode.ServerDeviceBusy,
                    Assert.IsType<ModbusException>(failure.InnerException).ExceptionCode);
            else
                Assert.IsAssignableFrom<IOException>(failure.InnerException);
            Assert.Equal(0, reconnects);
            await AssertPeerSawEof(stream, token);

            var read = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, DuplicateAddress, 1, token);
            using var recovered = await connections.AcceptTcpClientAsync(token);
            var request = await ReadRegisterRequest(recovered, true, ModbusFunctionCode.ReadHoldingRegisters,
                DuplicateAddress, 1, token);
            await recovered.GetStream().WriteAsync(MakeRegisterReply(request, true, CurrentValue), token);
            Assert.Equal(CurrentValue, Assert.Single(await read.WaitAsync(token)));
            Assert.Equal(2, connections.AcceptedCount);
            Assert.Equal(1, reconnects);
        }
        finally
        {
            client.Close();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoalescedWriteConfirmationsLeaveOnlyTheFirstConfirmationForTheWrite(bool rtuOverTcp)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp, FragmentTimeoutMs,
            Timeout.InfiniteTimeSpan, () => reconnects++);
        using var transport = ownedTransport;

        try
        {
            client.Connect();
            using var peer = await connections.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            var write = client.WriteSingleRegisterAsync(FragmentUnit, DuplicateAddress, DuplicateValue, token);
            var echo = await ReadRegisterRequest(peer, rtuOverTcp, ModbusFunctionCode.WriteSingleRegister,
                DuplicateAddress, DuplicateValue, token);
            await stream.WriteAsync(echo.Concat(echo).ToArray(), token);
            await write.WaitAsync(token);
            Assert.Equal(0, reconnects);

            var next = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, DuplicateAddress, 1, token);
            using var recovered = await connections.AcceptTcpClientAsync(token);
            var request = await ReadRegisterRequest(recovered, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters,
                DuplicateAddress, 1, token);
            await recovered.GetStream().WriteAsync(MakeRegisterReply(request, rtuOverTcp, DuplicateValue), token);
            Assert.Equal(DuplicateValue, Assert.Single(await next.WaitAsync(token)));
            await AssertPeerSawEof(stream, token);
            await VerifyFreshRegisterRoundTrip(client, recovered, rtuOverTcp, token, rtuOverTcp ? connections : null);
            Assert.Equal(rtuOverTcp ? 3 : 2, connections.AcceptedCount);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{(rtuOverTcp ? "RTU over TCP" : "Modbus TCP")} coalesced write confirmations: one write, fresh readback=0x{DuplicateValue:X4}");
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
    public async Task LateReplyCannotCompleteTheNextMatchingRequest(bool rtuOverTcp, bool isWrite)
    {
        var timeline = new ModbusTestTimeline(rtuOverTcp);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        // Allow the recovery peer to reply under runner load. This test checks reply identity,
        // while the partial-reply tests exercise the shorter idle deadline.
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp, 1000,
            Timeout.InfiniteTimeSpan, () =>
            {
                reconnects++;
                timeline.Mark($"client: automatic reconnect attempt {reconnects} started");
            });
        using var transport = ownedTransport;
        var function = isWrite ? ModbusFunctionCode.WriteSingleRegister : ModbusFunctionCode.ReadHoldingRegisters;
        var word = isWrite ? DuplicateValue : (ushort)1;

        try
        {
            client.Connect();
            using var oldPeer = await connections.AcceptTcpClientAsync(token);
            timeline.Mark("fixture: original connection accepted");
            var oldStream = oldPeer.GetStream();
            var first = StartRequest(DuplicateAddress);
            var request = await ReadRegisterRequest(oldPeer, rtuOverTcp, function, DuplicateAddress, word, token);
            var oldReply = isWrite ? request : MakeRegisterReply(request, rtuOverTcp, DuplicateValue);
            await oldStream.WriteAsync(oldReply, token);
            timeline.Mark("fixture: original response sent");
            await first.WaitAsync(token);
            if (!isWrite)
                Assert.Equal(DuplicateValue, Assert.Single(await (Task<ushort[]>)first));

            var nextAddress = isWrite ? DuplicateAddress : (ushort)(DuplicateAddress + 1);
            var oldSocketRequest = ObserveOldSocketRequest(oldPeer, rtuOverTcp, function, nextAddress, word, token);
            var newSocket = connections.AcceptTcpClientAsync(token);
            var second = StartRequest(nextAddress);
            var available = await Task.WhenAny(oldSocketRequest, newSocket).WaitAsync(token);
            var reused = ReferenceEquals(available, oldSocketRequest) && await oldSocketRequest;
            timeline.Mark($"fixture: next request uses old socket={reused}");
            if (reused)
            {
                // The second request is already on the wire before the first reply is repeated.
                await oldStream.WriteAsync(oldReply, token);
                timeline.Mark("fixture: late response sent on original socket");
                if (isWrite)
                    await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => second.WaitAsync(token));
                else
                    Assert.Same(newSocket, await Task.WhenAny(second, newSocket).WaitAsync(token));
            }
            else
            {
                using var isolated = await newSocket;
                var isolatedStream = isolated.GetStream();
                request = await ReadRegisterRequest(isolated, rtuOverTcp, function, nextAddress, word, token);
                Assert.False(await oldSocketRequest.WaitAsync(token));
                await TrySendLateReply(oldStream, oldReply, token);
                timeline.Mark("fixture: late response attempted on retired socket");
                if (isWrite)
                {
                    // The isolated server applies the write but never confirms it.
                    await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => second.WaitAsync(token));
                    await AssertPeerSawEof(isolatedStream, token);
                }
                else
                {
                    await isolatedStream.WriteAsync(MakeRegisterReply(request, rtuOverTcp, CurrentValue), token);
                    timeline.Mark("fixture: response sent on isolated socket");
                    Assert.Equal(CurrentValue, Assert.Single(await ((Task<ushort[]>)second).WaitAsync(token)));
                    timeline.Mark("client: isolated read completed");
                    await VerifyFreshRegisterRoundTrip(client, isolated, rtuOverTcp, token, connections);
                    Assert.Equal(3, connections.AcceptedCount);
                    Assert.Equal(0, reconnects);
                    TestContext.Current.TestOutputHelper?.WriteLine("RTU over TCP late duplicate read: next request isolated before dispatch.");
                    return;
                }
            }

            if (isWrite)
            {
                // The first request accepted on the next socket must be a new read, never a retransmitted write.
                if (!reused)
                    newSocket = connections.AcceptTcpClientAsync(token);
                second = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, nextAddress, 1, token);
            }

            using var recovered = await newSocket.WaitAsync(token);
            timeline.Mark("fixture: recovery connection accepted");
            request = await ReadRegisterRequest(recovered, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters,
                nextAddress, 1, token);
            timeline.Mark("fixture: recovery read request received");
            var expectedValue = isWrite ? DuplicateValue : CurrentValue;
            await recovered.GetStream().WriteAsync(MakeRegisterReply(request, rtuOverTcp, expectedValue), token);
            timeline.Mark("fixture: recovery reply sent");
            try
            {
                Assert.Equal(expectedValue, Assert.Single(await ((Task<ushort[]>)second).WaitAsync(token)));
            }
            catch (TimeoutException)
            {
                timeline.Mark("client: recovery read timed out");
                throw;
            }
            timeline.Mark("client: recovery read completed");
            await AssertPeerSawEof(oldStream, token);
            timeline.Mark("fixture: EOF observed on original socket");
            await VerifyFreshRegisterRoundTrip(client, recovered, rtuOverTcp, token, rtuOverTcp ? connections : null);
            Assert.Equal(rtuOverTcp ? 4 : 2, connections.AcceptedCount);
            Assert.Equal(1, reconnects);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{(rtuOverTcp ? "RTU over TCP" : "Modbus TCP")} late duplicate {(isWrite ? "write" : "read")}: " +
                $"second request sent on old socket={reused}, recovered value=0x{expectedValue:X4}, no write replay.");
        }
        finally
        {
            client.Close();
        }

        Task StartRequest(ushort address) => isWrite
            ? client.WriteSingleRegisterAsync(FragmentUnit, address, word, token)
            : client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, address, 1, token);
    }

    private static async Task<bool> ObserveOldSocketRequest(TcpClient peer, bool rtuOverTcp, ModbusFunctionCode function,
        ushort address, ushort word, CancellationToken token)
    {
        try
        {
            await ReadRegisterRequest(peer, rtuOverTcp, function, address, word, token);
            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
        catch (IOException ex) when (PeerDisconnected(ex))
        {
            return false;
        }
    }

    private static async Task TrySendLateReply(NetworkStream stream, byte[] reply, CancellationToken token)
    {
        try
        {
            await stream.WriteAsync(reply, token);
        }
        catch (IOException ex) when (PeerDisconnected(ex))
        {
            // A retired socket may reject the delayed response before it reaches the client.
        }
    }

    private static bool PeerDisconnected(IOException exception) => exception.InnerException is SocketException
        { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NotConnected or SocketError.Shutdown };
}
