using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public partial class LoopbackModbusTcpTests
{
    private const ushort InvalidReplyAddress = 200;

    public enum ReplyError
    {
        TransactionIdentifier,
        UnitIdentifier,
        Crc
    }

    [Theory]
    [InlineData(ReplyError.TransactionIdentifier, false)]
    [InlineData(ReplyError.TransactionIdentifier, true)]
    [InlineData(ReplyError.UnitIdentifier, false)]
    [InlineData(ReplyError.UnitIdentifier, true)]
    [InlineData(ReplyError.Crc, false)]
    [InlineData(ReplyError.Crc, true)]
    public async Task InvalidReplyCannotCompleteReadOrConfirmWrite(ReplyError error, bool isWrite)
    {
        const ushort invalidReadValue = 0xA3B9;
        const ushort validReadValue = 0x61E2;
        const ushort writeValue = 0x246D;
        var rtuOverTcp = error == ReplyError.Crc;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        var initialReadTimeout = rtuOverTcp ? FragmentTimeoutMs : Timeout.Infinite;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp, initialReadTimeout,
            Timeout.InfiniteTimeSpan, () => reconnects++, reconnectReadTimeout: Timeout.Infinite);
        using var transport = ownedTransport;

        try
        {
            client.Connect();
            using var firstPeer = await connections.AcceptTcpClientAsync(token);
            var firstStream = firstPeer.GetStream();
            var function = isWrite ? ModbusFunctionCode.WriteSingleRegister : ModbusFunctionCode.ReadHoldingRegisters;
            var expectedWord = isWrite ? writeValue : (ushort)1;
            Task<ushort[]>? read = isWrite ? null :
                client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, InvalidReplyAddress, 1, token);
            var pending = (Task?)read ?? client.WriteSingleRegisterAsync(FragmentUnit, InvalidReplyAddress, writeValue, token);
            var request = await ReadRegisterRequest(firstPeer, rtuOverTcp, function, InvalidReplyAddress, expectedWord, token);
            var reply = isWrite ? request.ToArray() : MakeRegisterReply(request, rtuOverTcp, invalidReadValue);
            switch (error)
            {
                case ReplyError.TransactionIdentifier:
                    reply[1] ^= 1;
                    break;
                case ReplyError.UnitIdentifier:
                    reply[6]++;
                    break;
                case ReplyError.Crc:
                    reply[^1] ^= 1;
                    break;
            }
            firstPeer.NoDelay = true;
            if (!rtuOverTcp)
            {
                await firstStream.WriteAsync(reply.AsMemory(0, 6), token);
                await Task.Delay(30, token);
                Assert.False(pending.IsCompleted);
                await firstStream.WriteAsync(reply.AsMemory(6), token);
            }
            else
            {
                await firstStream.WriteAsync(reply.AsMemory(), token);
            }

            var expectedValue = validReadValue;
            if (isWrite)
            {
                var failure = await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => pending.WaitAsync(token));
                if (rtuOverTcp)
                    Assert.IsType<TimeoutException>(failure.InnerException);
                else
                    Assert.IsAssignableFrom<IOException>(failure.InnerException);
                Assert.Equal(0, reconnects);
                expectedValue = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(ProtocolOffset(rtuOverTcp) + 4));
                read = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, InvalidReplyAddress, 1, token);
            }

            var accept = connections.AcceptTcpClientAsync(token);
            var firstCompleted = await Task.WhenAny(accept, read!).WaitAsync(token);
            Assert.True(ReferenceEquals(accept, firstCompleted),
                $"The read completed with {read!.Status} before a replacement connection received a valid reply.");
            using var recovered = await accept;
            await AssertPeerSawEof(firstStream, token);
            request = await ReadRegisterRequest(recovered, rtuOverTcp,
                ModbusFunctionCode.ReadHoldingRegisters, InvalidReplyAddress, 1, token);
            await recovered.GetStream().WriteAsync(MakeRegisterReply(request, rtuOverTcp, expectedValue), token);
            Assert.Equal(expectedValue, Assert.Single(await read!.WaitAsync(token)));
            await VerifyFreshRegisterRoundTrip(client, recovered, rtuOverTcp, token, rtuOverTcp ? connections : null);
            Assert.Equal(1, reconnects);
            Assert.Equal(rtuOverTcp ? 3 : 2, connections.AcceptedCount);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{error}, initial {(isWrite ? "write" : "read")}: reconnects={reconnects}, first request count=1, recovered register=0x{expectedValue:X4}");
        }
        finally
        {
            client.Close();
        }
    }

    [Theory]
    [InlineData(false, ModbusExceptionCode.IllegalDataAddress)]
    [InlineData(false, ModbusExceptionCode.Acknowledge)]
    [InlineData(false, ModbusExceptionCode.ServerDeviceBusy)]
    [InlineData(true, ModbusExceptionCode.IllegalDataAddress)]
    [InlineData(true, ModbusExceptionCode.Acknowledge)]
    [InlineData(true, ModbusExceptionCode.ServerDeviceBusy)]
    public async Task ProtocolExceptionPreservesCodeOnReadsAndWrites(bool rtuOverTcp, ModbusExceptionCode code)
    {
        const ushort writeValue = 0x7ABD;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp, Timeout.Infinite,
            Timeout.InfiniteTimeSpan, () => reconnects++);
        using var transport = ownedTransport;

        try
        {
            client.Connect();
            using var peer = await connections.AcceptTcpClientAsync(token);
            var read = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, InvalidReplyAddress, 1, token);
            var request = await ReadRegisterRequest(peer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters,
                InvalidReplyAddress, 1, token);
            await SendRegisterReplyInFragments(peer, MakeExceptionReply(request, rtuOverTcp, code), read, token);
            Assert.Equal(code, (await Assert.ThrowsAsync<ModbusException>(() => read.WaitAsync(token))).ExceptionCode);

            var write = client.WriteSingleRegisterAsync(FragmentUnit, InvalidReplyAddress, writeValue, token);
            request = await ReadRegisterRequest(peer, rtuOverTcp, ModbusFunctionCode.WriteSingleRegister,
                InvalidReplyAddress, writeValue, token);
            await SendRegisterReplyInFragments(peer, MakeExceptionReply(request, rtuOverTcp, code), write, token);
            Assert.Equal(code, (await Assert.ThrowsAsync<ModbusException>(() => write.WaitAsync(token))).ExceptionCode);

            await VerifyFreshRegisterRoundTrip(client, peer, rtuOverTcp, token,
                writeConnections: rtuOverTcp ? connections : null);
            Assert.Equal(0, reconnects);
            Assert.Equal(rtuOverTcp ? 2 : 1, connections.AcceptedCount);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{(rtuOverTcp ? "RTU over TCP" : "Modbus TCP")}: read and write reported 0x{(byte)code:X2}, reconnects={reconnects}");
        }
        finally
        {
            client.Close();
        }
    }

    private static byte[] MakeExceptionReply(byte[] request, bool rtuOverTcp, ModbusExceptionCode code)
    {
        var offset = ProtocolOffset(rtuOverTcp);
        var response = new byte[rtuOverTcp ? 5 : 9];
        request.AsSpan(0, offset + 2).CopyTo(response);
        response[offset + 1] |= 0x80;
        response[offset + 2] = (byte)code;
        if (rtuOverTcp)
            BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(3), ModbusCrc(response.AsSpan(0, 3)));
        else
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4), 3);
        return response;
    }

    private static async Task VerifyFreshRegisterRoundTrip(RetryModbusTcpClientBase client, TcpClient peer,
        bool rtuOverTcp, CancellationToken token, LoopbackConnections? readConnections = null,
        LoopbackConnections? writeConnections = null)
    {
        const ushort freshAddress = InvalidReplyAddress + 1;
        const ushort freshValue = 0xB84E;
        var write = client.WriteSingleRegisterAsync(FragmentUnit, freshAddress, freshValue, token);
        using var writePeer = writeConnections is null ? null : await writeConnections.AcceptTcpClientAsync(token);
        var currentPeer = writePeer ?? peer;
        var request = await ReadRegisterRequest(currentPeer, rtuOverTcp, ModbusFunctionCode.WriteSingleRegister, freshAddress, freshValue, token);
        var appliedValue = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(ProtocolOffset(rtuOverTcp) + 4));
        await currentPeer.GetStream().WriteAsync(request, token);
        await write.WaitAsync(token);

        var read = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, freshAddress, 1, token);
        using var readPeer = readConnections is null ? null : await readConnections.AcceptTcpClientAsync(token);
        var responsePeer = readPeer ?? currentPeer;
        request = await ReadRegisterRequest(responsePeer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters, freshAddress, 1, token);
        await responsePeer.GetStream().WriteAsync(MakeRegisterReply(request, rtuOverTcp, appliedValue), token);
        Assert.Equal(freshValue, Assert.Single(await read.WaitAsync(token)));
    }
}
