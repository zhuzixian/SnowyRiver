using FluentModbus;
using System.Buffers.Binary;
using System.Net.Sockets;

namespace SnowyRiver.Modbus.FluentModbus;

internal sealed class ValidatingModbusTcpStream(Socket socket, NetworkStream transport, bool rtuOverTcp = false)
    : NetworkStream(socket)
{
    private const int MbapLength = 7;
    private const int WriteEchoPduLength = 5;
    private const int MaxRtuWriteEchoesPerConnection = 1024;
    private readonly byte[] _responsePrefix = new byte[MbapLength + WriteEchoPduLength];
    private readonly int _pduOffset = rtuOverTcp ? 1 : MbapLength;
    private readonly Dictionary<int, HashSet<uint>?>? _rtuRequests = rtuOverTcp ? [] : null;
    private readonly bool _useSendPackets = rtuOverTcp && OperatingSystem.IsWindows();
    private int _rtuRequestKey;
    private int _trackedRtuWriteCount;
    private HashSet<uint>? _pendingRtuWriteEchoes;
    private int _receivedLength;
    private ushort? _firstTransactionIdentifier;
    private ushort _transactionIdentifier;
    private byte _unitIdentifier;
    private ModbusFunctionCode _functionCode;
    private int? _expectedReadByteCount;
    private uint? _expectedWriteEcho;

    public bool AmbiguousRtuWriteException { get; private set; }
    internal Action? OnSend { get; set; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var received = transport.Read(buffer[..GetReadLength(buffer.Length)]);
        ValidateResponse(buffer[..received]);
        return received;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var received = await transport.ReadAsync(buffer[..GetReadLength(buffer.Length)], cancellationToken).ConfigureAwait(false);
        ValidateResponse(buffer.Span[..received]);
        return received;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        TrackRequest(buffer);
        OnSend?.Invoke();
        transport.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TrackRequest(buffer.Span);
        if (_useSendPackets) return SendRtuRequestAsync(buffer, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        OnSend?.Invoke();
        return transport.WriteAsync(buffer, cancellationToken);
    }

    private async ValueTask SendRtuRequestAsync(ReadOnlyMemory<byte> request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Windows SendPacketsAsync avoids the first ordinary send delay on each fresh RTU socket.
        var socket = Socket;
        using var send = new SocketAsyncEventArgs { SendPacketsElements = [new SendPacketsElement(request, true)] };
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        send.Completed += (_, _) => completed.SetResult();
        token.ThrowIfCancellationRequested();
        OnSend?.Invoke();
        if (socket.SendPacketsAsync(send))
        {
            // A canceled, potentially partial send must retire this socket. Wait for completion before releasing its buffer.
            using var abortSend = token.UnsafeRegister(static state => ((Socket)state!).Dispose(), socket);
            await completed.Task.ConfigureAwait(false);
        }

        if (token.IsCancellationRequested || send.SocketError != SocketError.Success || send.BytesTransferred != request.Length)
        {
            Close();
            token.ThrowIfCancellationRequested();
            var cause = send.SocketError == SocketError.Success ? null : new SocketException((int)send.SocketError);
            throw new IOException("The Modbus RTU request did not send completely on the TCP connection.", cause);
        }
    }

    private void TrackRequest(ReadOnlySpan<byte> request)
    {
        // FluentModbus sends a complete request per write, and the retry client serializes requests.
        if (transport.DataAvailable)
            throw new ConnectionRefreshRequiredException("The previous Modbus connection has unread response data.");
        _unitIdentifier = request[_pduOffset - 1];
        _receivedLength = 0;
        AmbiguousRtuWriteException = false;
        var pdu = request[_pduOffset..];
        _functionCode = (ModbusFunctionCode)pdu[0];
        _expectedReadByteCount = _functionCode switch
        {
            ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs =>
                (BinaryPrimitives.ReadUInt16BigEndian(pdu[3..]) + 7) / 8,
            ModbusFunctionCode.ReadHoldingRegisters or ModbusFunctionCode.ReadInputRegisters or
                ModbusFunctionCode.ReadWriteMultipleRegisters => BinaryPrimitives.ReadUInt16BigEndian(pdu[3..]) * 2,
            _ => null
        };
        _expectedWriteEcho = _functionCode is ModbusFunctionCode.WriteSingleCoil or ModbusFunctionCode.WriteSingleRegister or
            ModbusFunctionCode.WriteMultipleCoils or ModbusFunctionCode.WriteMultipleRegisters
            ? BinaryPrimitives.ReadUInt32BigEndian(pdu[1..])
            : null;

        if (_rtuRequests is not null)
        {
            TrackRtuRequest(_rtuRequests);
        }
        else
        {
            _transactionIdentifier = BinaryPrimitives.ReadUInt16BigEndian(request);
            // FluentModbus increments the 16-bit transaction ID, including across reconnects.
            if (_firstTransactionIdentifier == _transactionIdentifier)
                throw new ConnectionRefreshRequiredException("The Modbus TCP transaction identifiers wrapped on this connection.");
            _firstTransactionIdentifier ??= _transactionIdentifier;
        }
    }

    private void TrackRtuRequest(Dictionary<int, HashSet<uint>?> requests)
    {
        _pendingRtuWriteEchoes = null;
        if (_unitIdentifier == 0)
            return; // Broadcast writes have no response.

        var requestKey = (_unitIdentifier << 8) | (byte)_functionCode;
        if (_expectedWriteEcho is not { } echo)
        {
            // Read replies do not echo the requested address.
            if (!requests.TryAdd(requestKey, null))
                throw new ConnectionRefreshRequiredException("The RTU unit and function already used this TCP connection.");
            return;
        }

        if (_trackedRtuWriteCount >= MaxRtuWriteEchoesPerConnection)
            throw new ConnectionRefreshRequiredException("The RTU connection reached its write echo history limit.");

        if (!requests.TryGetValue(requestKey, out var echoes))
            echoes = [];
        if (echoes is null || !echoes.Add(echo))
            throw new ConnectionRefreshRequiredException("The RTU write response could match an earlier request on this connection.");

        // Reuse this unit and function only after receiving a valid acknowledgement.
        requests[requestKey] = null;
        _rtuRequestKey = requestKey;
        _pendingRtuWriteEchoes = echoes;
        _trackedRtuWriteCount++;
    }

    private int GetReadLength(int capacity)
    {
        // Read the header first, then leave any following ADU in the socket.
        var prefixLength = rtuOverTcp ? _pduOffset + 1 : MbapLength;
        if (_receivedLength < prefixLength)
            return Math.Min(capacity, prefixLength - _receivedLength);

        var frameLength = rtuOverTcp ? GetRtuFrameLength() :
            BinaryPrimitives.ReadUInt16BigEndian(_responsePrefix.AsSpan(4)) + 6;
        var remaining = frameLength - _receivedLength;
        // A further RTU read after the expected end means FluentModbus has not accepted the CRC.
        return remaining > 0 ? Math.Min(capacity, remaining) : capacity;
    }

    private int GetRtuFrameLength()
    {
        const int envelopeLength = 3; // Unit identifier and two CRC bytes.
        if (_responsePrefix[_pduOffset] == ((byte)_functionCode | 0x80))
            return envelopeLength + 2;
        if (_expectedReadByteCount is { } count)
            return envelopeLength + 2 + count;
        if (_expectedWriteEcho.HasValue)
            return envelopeLength + WriteEchoPduLength;
        return 0;
    }

    private void ValidateResponse(ReadOnlySpan<byte> response)
    {
        if (response.IsEmpty)
            return;

        var prefixRemainder = _responsePrefix.AsSpan(Math.Min(_receivedLength, _responsePrefix.Length));
        response[..Math.Min(response.Length, prefixRemainder.Length)].CopyTo(prefixRemainder);
        _receivedLength += response.Length;
        if (_receivedLength < _pduOffset)
            return;

        var unitIdentifier = _responsePrefix[_pduOffset - 1];
        if (rtuOverTcp)
        {
            if (unitIdentifier != _unitIdentifier)
                RejectResponse($"Modbus RTU response unit {unitIdentifier} does not match request unit {_unitIdentifier}.");
        }
        else
        {
            var transactionIdentifier = BinaryPrimitives.ReadUInt16BigEndian(_responsePrefix);
            if (transactionIdentifier != _transactionIdentifier || unitIdentifier != _unitIdentifier)
            {
                RejectResponse("Modbus TCP response identifiers do not match the request. " +
                    $"Expected transaction {_transactionIdentifier} and unit {_unitIdentifier}, " +
                    $"received transaction {transactionIdentifier} and unit {unitIdentifier}.");
            }

            var lengthField = BinaryPrimitives.ReadUInt16BigEndian(_responsePrefix.AsSpan(4));
            if (lengthField is < 2 or > 254)
                RejectResponse($"Modbus TCP response length field {lengthField} is outside the valid range.");
            if (_receivedLength > lengthField + 6)
                RejectResponse($"Modbus TCP response exceeded its declared length of {lengthField + 6} bytes.");
        }

        if (_receivedLength == _pduOffset)
            return;

        var pdu = _responsePrefix.AsSpan(_pduOffset, Math.Min(_receivedLength, _responsePrefix.Length) - _pduOffset);
        var function = pdu[0];
        if (function == ((byte)_functionCode | 0x80))
        {
            ValidateResponseLength(2);
            if (_pendingRtuWriteEchoes is { Count: > 1 } && _receivedLength == 5 && HasValidRtuCrc(5))
            {
                // An exception has no echo to distinguish the current write from a prior one.
                AmbiguousRtuWriteException = true;
                Close();
            }
            return; // FluentModbus verifies the RTU CRC and reports the exception code.
        }
        if (function != (byte)_functionCode)
            RejectResponse($"Modbus response function 0x{function:X2} does not match request function 0x{(byte)_functionCode:X2}.");

        if (_expectedReadByteCount is { } byteCount)
        {
            ValidateResponseLength(2 + byteCount);
            if (pdu.Length >= 2 && pdu[1] != byteCount)
                RejectResponse($"Modbus read response byte count {pdu[1]} does not match the expected {byteCount} bytes.");
        }
        else if (_expectedWriteEcho is { } echo)
        {
            ValidateResponseLength(WriteEchoPduLength);
            if (pdu.Length >= WriteEchoPduLength && BinaryPrimitives.ReadUInt32BigEndian(pdu[1..]) != echo)
                RejectResponse($"Modbus write response for function 0x{function:X2} did not echo the request address and value or quantity.");
            if (_pendingRtuWriteEchoes is { } echoes && _receivedLength == 8 && HasValidRtuCrc(8))
            {
                _rtuRequests![_rtuRequestKey] = echoes;
                _pendingRtuWriteEchoes = null;
            }
        }
    }

    private bool HasValidRtuCrc(int frameLength)
    {
        var crc = 0xFFFF;
        var dataLength = frameLength - sizeof(ushort);
        foreach (var value in _responsePrefix.AsSpan(0, dataLength))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xA001;
        }
        return crc == BinaryPrimitives.ReadUInt16LittleEndian(_responsePrefix.AsSpan(dataLength));
    }

    private void ValidateResponseLength(int pduLength)
    {
        var expectedLength = _pduOffset + pduLength + (rtuOverTcp ? 2 : 0);
        if (rtuOverTcp)
        {
            if (_receivedLength > expectedLength)
                RejectResponse($"Modbus RTU response exceeded the expected length of {expectedLength} bytes.");
        }
        else
        {
            var declaredLength = BinaryPrimitives.ReadUInt16BigEndian(_responsePrefix.AsSpan(4)) + 6;
            if (declaredLength != expectedLength)
                RejectResponse($"Modbus TCP response declares {declaredLength} bytes. Expected {expectedLength} bytes.");
        }
    }

    private void RejectResponse(string message)
    {
        // Unread bytes belong to the rejected response and must stay on this connection.
        Close();
        throw new IOException(message);
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
                transport.Dispose();
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    internal sealed class ConnectionRefreshRequiredException(string message) : Exception(message);
}
