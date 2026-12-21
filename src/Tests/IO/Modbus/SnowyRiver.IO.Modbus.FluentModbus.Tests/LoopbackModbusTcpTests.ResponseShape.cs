using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public partial class LoopbackModbusTcpTests
{
    private const ushort ShapeAddress = 220;
    private const ushort WriteValue = 0x7A5C;

    public enum ResponseMismatch
    {
        ReadFunction,
        ReadByteCount,
        ReadShortFrame,
        ReadLongFrame,
        WriteFunction,
        SingleWriteAddress,
        SingleWriteValue,
        MultipleWriteQuantity,
        WriteLongFrame
    }

    [Theory]
    [InlineData(false, ResponseMismatch.ReadFunction)]
    [InlineData(false, ResponseMismatch.ReadByteCount)]
    [InlineData(false, ResponseMismatch.ReadShortFrame)]
    [InlineData(false, ResponseMismatch.ReadLongFrame)]
    [InlineData(false, ResponseMismatch.WriteFunction)]
    [InlineData(false, ResponseMismatch.SingleWriteAddress)]
    [InlineData(false, ResponseMismatch.SingleWriteValue)]
    [InlineData(false, ResponseMismatch.MultipleWriteQuantity)]
    [InlineData(false, ResponseMismatch.WriteLongFrame)]
    [InlineData(true, ResponseMismatch.ReadFunction)]
    [InlineData(true, ResponseMismatch.ReadByteCount)]
    [InlineData(true, ResponseMismatch.ReadShortFrame)]
    [InlineData(true, ResponseMismatch.ReadLongFrame)]
    [InlineData(true, ResponseMismatch.WriteFunction)]
    [InlineData(true, ResponseMismatch.SingleWriteAddress)]
    [InlineData(true, ResponseMismatch.SingleWriteValue)]
    [InlineData(true, ResponseMismatch.MultipleWriteQuantity)]
    [InlineData(true, ResponseMismatch.WriteLongFrame)]
    public Task ResponseMustMatchTheRequestShape(bool rtuOverTcp, ResponseMismatch mismatch)
        => VerifyResponseShape(rtuOverTcp, mismatch, TimeSpan.Zero, TestContext.Current.CancellationToken);

    [Fact]
    public Task ShapeRecoveryCanReceiveAFragmentedReplyAfterTheShortIdleWindow()
        => VerifyResponseShape(rtuOverTcp: false, ResponseMismatch.ReadLongFrame,
            TimeSpan.FromMilliseconds(FragmentTimeoutMs + 150), TestContext.Current.CancellationToken);

    private static async Task VerifyResponseShape(bool rtuOverTcp, ResponseMismatch mismatch,
        TimeSpan recoveryDelay, CancellationToken cancellationToken)
    {
        const ushort invalidReadValue = 0xC927;
        const ushort validReadValue = 0xB380;
        const ushort secondWriteValue = 0x6D35;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var reconnects = 0;
        // RTU's malformed short frame may be rejected when the receive window expires. A valid recovery
        // reply is bounded by the test deadline instead of that short receive window.
        var initialReadTimeout = rtuOverTcp ? FragmentTimeoutMs : Timeout.Infinite;
        var (client, ownedTransport) = CreatePartialReplyClient(connections, rtuOverTcp, initialReadTimeout,
            Timeout.InfiniteTimeSpan, () => reconnects++, reconnectReadTimeout: Timeout.Infinite);
        using var transport = ownedTransport;
        var offset = ProtocolOffset(rtuOverTcp);
        var isRead = mismatch is ResponseMismatch.ReadFunction or ResponseMismatch.ReadByteCount or
            ResponseMismatch.ReadShortFrame or ResponseMismatch.ReadLongFrame;
        var isMultipleWrite = mismatch == ResponseMismatch.MultipleWriteQuantity;

        try
        {
            client.Connect();
            using var firstPeer = await connections.AcceptTcpClientAsync(token);
            var firstStream = firstPeer.GetStream();
            Task<ushort[]>? read = null;
            Task pending;
            byte[] request;
            byte[] response;
            ushort recoveryValue;
            if (isRead)
            {
                read = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, ShapeAddress, 1, token);
                pending = read;
                request = await ReadRegisterRequest(firstPeer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters,
                    ShapeAddress, 1, token);
                response = MakeRegisterReply(request, rtuOverTcp, invalidReadValue);
                recoveryValue = validReadValue;
            }
            else if (isMultipleWrite)
            {
                pending = client.WriteMultipleRegistersAsync(FragmentUnit, ShapeAddress,
                    new[] { WriteValue, secondWriteValue }, token);
                request = await ReadTwoRegisterWrite(firstPeer, rtuOverTcp, ShapeAddress, WriteValue, secondWriteValue, token);
                response = MakeMultipleRegisterEcho(request, rtuOverTcp);
                recoveryValue = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(offset + 7));
            }
            else
            {
                pending = client.WriteSingleRegisterAsync(FragmentUnit, ShapeAddress, WriteValue, token);
                request = await ReadRegisterRequest(firstPeer, rtuOverTcp, ModbusFunctionCode.WriteSingleRegister,
                    ShapeAddress, WriteValue, token);
                response = request.ToArray();
                recoveryValue = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(offset + 4));
            }

            response = CreateMismatchedResponse(response, rtuOverTcp, mismatch);
            await firstStream.WriteAsync(response.AsMemory(), token);
            if (!isRead)
            {
                var failure = await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => pending.WaitAsync(token));
                Assert.IsAssignableFrom<IOException>(failure.InnerException);
                Assert.Equal(0, reconnects);
                read = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, ShapeAddress, 1, token);
            }

            var accepting = connections.AcceptTcpClientAsync(token);
            var completed = await Task.WhenAny(accepting, read!).WaitAsync(token);
            Assert.True(ReferenceEquals(accepting, completed),
                $"The read finished with {read!.Status} before the server sent a matching reply. {read.Exception}");
            using var recovered = await accepting;
            await AssertPeerSawEof(firstStream, token);
            request = await ReadRegisterRequest(recovered, rtuOverTcp,
                ModbusFunctionCode.ReadHoldingRegisters, ShapeAddress, 1, token);
            if (recoveryDelay > TimeSpan.Zero)
                await Task.Delay(recoveryDelay, token);
            await SendRegisterReplyInFragments(recovered, MakeRegisterReply(request, rtuOverTcp, recoveryValue),
                read!, token);
            Assert.Equal(recoveryValue, Assert.Single(await read!.WaitAsync(token)));
            var readConnections = rtuOverTcp ? connections : null;
            if (isMultipleWrite)
                await VerifyFreshMultipleRegisterRoundTrip(client, recovered, rtuOverTcp, token, readConnections);
            else
                await VerifyFreshRegisterRoundTrip(client, recovered, rtuOverTcp, token, readConnections);
            Assert.Equal(1, reconnects);
            Assert.Equal(rtuOverTcp ? 3 : 2, connections.AcceptedCount);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{(rtuOverTcp ? "RTU over TCP" : "Modbus TCP")} {mismatch}: reconnects={reconnects}, " +
                $"original request count=1, readback=0x{recoveryValue:X4}");
        }
        finally
        {
            client.Close();
        }
    }

    private static byte[] CreateMismatchedResponse(byte[] response, bool rtuOverTcp, ResponseMismatch mismatch)
    {
        var offset = ProtocolOffset(rtuOverTcp);
        switch (mismatch)
        {
            case ResponseMismatch.ReadFunction:
                response[offset + 1] = (byte)ModbusFunctionCode.ReadInputRegisters;
                break;
            case ResponseMismatch.WriteFunction:
                response[offset + 1] = (byte)ModbusFunctionCode.WriteSingleCoil;
                break;
            case ResponseMismatch.ReadByteCount:
                response[offset + 2] = 1;
                break;
            case ResponseMismatch.SingleWriteAddress:
                response[offset + 3] ^= 1;
                break;
            case ResponseMismatch.SingleWriteValue:
                response[offset + 5] ^= 1;
                break;
            case ResponseMismatch.MultipleWriteQuantity:
                response[offset + 5] = 1;
                break;
            case ResponseMismatch.ReadShortFrame:
                Array.Resize(ref response, response.Length - 1);
                break;
            case ResponseMismatch.ReadLongFrame:
            case ResponseMismatch.WriteLongFrame:
                Array.Resize(ref response, response.Length + 2);
                if (rtuOverTcp)
                    response[^4] ^= 1; // The extra payload must not leave a valid shorter frame at the front.
                break;
        }
        SetResponseEnvelope(response, rtuOverTcp);
        return response;
    }

    private static void SetResponseEnvelope(byte[] frame, bool rtuOverTcp)
    {
        if (rtuOverTcp)
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(frame.Length - 2), ModbusCrc(frame.AsSpan(0, frame.Length - 2)));
        else
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(frame.Length - 6));
    }

    private static async Task<byte[]> ReadTwoRegisterWrite(TcpClient peer, bool rtuOverTcp, ushort address,
        ushort firstValue, ushort secondValue, CancellationToken token)
    {
        var offset = ProtocolOffset(rtuOverTcp);
        var bytes = new byte[rtuOverTcp ? 13 : 17];
        await peer.GetStream().ReadExactlyAsync(bytes, token);
        Assert.Equal(FragmentUnit, bytes[offset]);
        Assert.Equal((byte)ModbusFunctionCode.WriteMultipleRegisters, bytes[offset + 1]);
        Assert.Equal(address, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 2)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 4)));
        Assert.Equal(4, bytes[offset + 6]);
        Assert.Equal(firstValue, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 7)));
        Assert.Equal(secondValue, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 9)));
        if (rtuOverTcp)
            Assert.Equal(ModbusCrc(bytes.AsSpan(0, 11)), BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(11)));
        else
            Assert.Equal(11, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4)));
        return bytes;
    }

    private static byte[] MakeMultipleRegisterEcho(byte[] request, bool rtuOverTcp)
    {
        var response = new byte[rtuOverTcp ? 8 : 12];
        request.AsSpan(0, ProtocolOffset(rtuOverTcp) + 6).CopyTo(response);
        SetResponseEnvelope(response, rtuOverTcp);
        return response;
    }

    private static async Task VerifyFreshMultipleRegisterRoundTrip(RetryModbusTcpClientBase client, TcpClient peer,
        bool rtuOverTcp, CancellationToken token, LoopbackConnections? readConnections)
    {
        const ushort address = ShapeAddress + 2;
        const ushort firstValue = 0x0EA3;
        const ushort secondValue = 0x52B4;
        var write = client.WriteMultipleRegistersAsync(FragmentUnit, address, new[] { firstValue, secondValue }, token);
        var request = await ReadTwoRegisterWrite(peer, rtuOverTcp, address, firstValue, secondValue, token);
        var offset = ProtocolOffset(rtuOverTcp);
        var saved = request.AsSpan(offset + 7, 4).ToArray();
        await SendRegisterReplyInFragments(peer, MakeMultipleRegisterEcho(request, rtuOverTcp), write, token);
        await write.WaitAsync(token);
        var read = client.ReadHoldingRegistersAsync<ushort>(FragmentUnit, address, 2, token);
        using var readPeer = readConnections is null ? null : await readConnections.AcceptTcpClientAsync(token);
        var responsePeer = readPeer ?? peer;
        request = await ReadRegisterRequest(responsePeer, rtuOverTcp, ModbusFunctionCode.ReadHoldingRegisters, address, 2, token);
        var reply = new byte[rtuOverTcp ? 9 : 13];
        request.AsSpan(0, offset + 2).CopyTo(reply);
        reply[offset + 2] = 4;
        saved.CopyTo(reply.AsSpan(offset + 3));
        SetResponseEnvelope(reply, rtuOverTcp);
        await SendRegisterReplyInFragments(responsePeer, reply, read, token);
        Assert.Equal(new[] { firstValue, secondValue }, await read.WaitAsync(token));
    }
}
