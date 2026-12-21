using System.Runtime.CompilerServices;
using System.Text;

namespace SnowyRiver.IO.SerialPort;

internal sealed class SerialLineReader(Func<CancellationToken, ValueTask<int>> readByteAsync)
{
    private static readonly int[] SimpleDelimiterPrefixLengths = [0, 0];

    private readonly byte[] _byteBuffer = new byte[1];
    private readonly Queue<byte> _retainedBytes = new();
    private readonly Queue<byte> _replayBytes = new();
    private readonly Queue<DecodedChunk> _chunks = new();
    private int _undecodedBytes;
    private int _consumedInChunk;
    private bool _opaqueTail;
    private char[] _charBuffer = [];
    private int _nextChar;
    private int _decodedChars;
    private Encoding? _encoding;
    private DecoderFallback? _fallback;
    private Decoder? _decoder;
    private string? _cachedDelimiter;
    private int[] _prefixLengths = SimpleDelimiterPrefixLengths;
    private (StringBuilder? Text, int MatchedLength)? _interruptedLine;
    private int _interruptedOffset;

    public async Task<string> ReadAsync(Encoding encoding, string newLine, CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask<int>>? readByte = null, int? maxLength = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(newLine);
        cancellationToken.ThrowIfCancellationRequested();
        readByte ??= readByteAsync;

        var fallback = encoding.DecoderFallback;
        var framingChanged = _cachedDelimiter != newLine ||
            !ReferenceEquals(encoding, _encoding) || !ReferenceEquals(fallback, _fallback);
        if (_interruptedLine is { Text: null } && framingChanged)
            throw new InvalidOperationException("Finish discarding the oversized line with its original encoding and delimiter, or discard the input buffer.");

        if (_cachedDelimiter != newLine)
        {
            if (_interruptedLine is not null)
            {
                ResetText();
            }

            _prefixLengths = newLine.Length == 1 || newLine == "\r\n"
                ? SimpleDelimiterPrefixLengths
                : BuildDelimiterPrefixLengths(newLine);
            _cachedDelimiter = newLine;
        }

        EnsureDecoder(encoding);

        var result = _interruptedLine?.Text ?? new StringBuilder();
        var discarding = _interruptedLine is { Text: null };
        var matchedLength = _interruptedLine?.MatchedLength ?? 0;
        if (_interruptedOffset > 0)
        {
            result.Remove(0, _interruptedOffset);
            _interruptedOffset = 0;
            matchedLength = 0;
            foreach (var segment in result.GetChunks())
                foreach (var character in segment.Span)
                    matchedLength = MatchDelimiterCharacter(newLine, _prefixLengths, matchedLength, character);
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_nextChar == _decodedChars)
                {
                    var nextByte = _replayBytes.TryDequeue(out var replay)
                        ? replay : await readByte(cancellationToken).ConfigureAwait(false);
                    if (nextByte < 0)
                    {
                        throw new EndOfStreamException();
                    }

                    try
                    {
                        Decode((byte)nextByte, retain: !discarding);
                    }
                    catch (DecoderFallbackException) when (discarding)
                    {
                        // A bad multibyte sequence can end at the first byte of the delimiter.
                        // Retry that byte with a clean decoder before continuing the discard.
                        _decoder!.Reset();
                        matchedLength = 0;
                        try
                        {
                            Decode((byte)nextByte, retain: false);
                        }
                        catch (DecoderFallbackException)
                        {
                            _decoder!.Reset();
                            _decodedChars = 0;
                        }
                    }
                    if (_decodedChars == 0)
                    {
                        continue;
                    }
                }

                var start = _nextChar;
                var tooLong = false;
                while (_nextChar < _decodedChars)
                {
                    matchedLength = MatchDelimiterCharacter(newLine, _prefixLengths, matchedLength, _charBuffer[_nextChar++]);
                    if (!discarding && maxLength is int limit &&
                        (long)result.Length + _nextChar - start - matchedLength > limit)
                    {
                        tooLong = true;
                        break;
                    }
                    if (matchedLength == newLine.Length)
                    {
                        break;
                    }
                }

                if (tooLong)
                {
                    ClearRetainedInput();
                    _interruptedLine = matchedLength == newLine.Length ? null : (null, matchedLength);
                    if (_interruptedLine is null && _nextChar < _decodedChars)
                        _chunks.Enqueue(new DecodedChunk(_decodedChars - _nextChar, 0, false));
                    break;
                }
                if (!discarding)
                    result.Append(_charBuffer, start, _nextChar - start);
                if (matchedLength == newLine.Length)
                {
                    _interruptedLine = null;
                    if (discarding)
                    {
                        if (_nextChar < _decodedChars)
                            _chunks.Enqueue(new DecodedChunk(_decodedChars - _nextChar, 0, false));
                        discarding = false;
                        matchedLength = 0;
                        continue;
                    }
                    ConsumeCharacters(result.Length);
                    return result.ToString(0, result.Length - newLine.Length);
                }
            }
        }
        catch (Exception ex) when (ex is TimeoutException ||
            (discarding && ex is IOException and not EndOfStreamException) ||
            (cancellationToken.IsCancellationRequested &&
             ex is (OperationCanceledException or IOException) and not EndOfStreamException))
        {
            _interruptedLine = (discarding ? null : result, matchedLength);
            throw;
        }
        catch (DecoderFallbackException)
        {
            RecoverInputAfterDecodingFailure();
            throw;
        }
        catch
        {
            ResetText();
            throw;
        }

        throw new InvalidDataException($"The serial line exceeded the configured limit of {maxLength} characters.");
    }

    public void Reset()
    {
        _replayBytes.Clear();
        ResetText();
    }

    public void PrepareByteRead()
    {
        EnsureNotDiscarding();
        if (_consumedInChunk > 0 || (_chunks.TryPeek(out var chunk) && chunk.Bytes == 0) ||
            (_opaqueTail && DecoderHasPendingInput()))
            throw new InvalidOperationException("Finish reading the buffered characters or discard the input buffer before reading bytes.");

        ReplayRetainedInput();
    }

    public int ReadBufferedBytes(Span<byte> destination)
    {
        var count = Math.Min(destination.Length, _replayBytes.Count);
        for (var i = 0; i < count; i++) destination[i] = _replayBytes.Dequeue();
        return count;
    }

    public int BufferedByteCount => _replayBytes.Count + _retainedBytes.Count;

    public int ReadCharacters(Encoding encoding, Span<char> destination, Func<int> readByte, Func<bool> hasAvailableBytes)
    {
        if (destination.IsEmpty) return 0;
        EnsureNotDiscarding();
        EnsureDecoder(encoding);
        var count = 0;
        try
        {
            while (count < destination.Length)
            {
                if (TryReadCharacter(out var value))
                {
                    destination[count++] = value;
                    continue;
                }
                if (count > 0 && _replayBytes.Count == 0 && !hasAvailableBytes()) break;
                DecodeNextByte(readByte);
            }
        }
        catch (DecoderFallbackException)
        {
            count = 0;
            RecoverInputAfterDecodingFailure();
            throw;
        }
        finally
        {
            ConsumeCharacters(count);
        }
        return count;
    }

    public string ReadExisting(Encoding encoding, Func<int> readByte, Func<bool> hasAvailableBytes)
    {
        EnsureNotDiscarding();
        EnsureDecoder(encoding);
        var result = new StringBuilder();
        try
        {
            while (true)
            {
                if (TryReadCharacter(out var value)) result.Append(value);
                else if (_replayBytes.Count > 0 || hasAvailableBytes()) DecodeNextByte(readByte);
                else break;
            }
        }
        catch (DecoderFallbackException)
        {
            result.Clear();
            RecoverInputAfterDecodingFailure();
            throw;
        }
        finally
        {
            ConsumeCharacters(result.Length);
        }
        return result.ToString();
    }

    private void EnsureNotDiscarding()
    {
        if (_interruptedLine is { Text: null })
            throw new InvalidOperationException("Finish discarding the oversized line or discard the input buffer before changing the read method.");
    }

    private void ResetText()
    {
        _nextChar = 0;
        _decodedChars = 0;
        _encoding = null;
        _fallback = null;
        _decoder = null;
        _interruptedLine = null;
        _interruptedOffset = 0;
        ClearRetainedInput();
    }

    private void RecoverInputAfterDecodingFailure()
    {
        if (_consumedInChunk > 0)
        {
            // A previous successful character read already delivered part of this byte group.
            var deliveredChunk = _chunks.Peek();
            for (var i = 0; i < deliveredChunk.Bytes; i++) _retainedBytes.Dequeue();
        }
        ReplayRetainedInput();
    }

    private void ReplayRetainedInput()
    {
        if (_retainedBytes.Count != 0)
        {
            // Retained input precedes any bytes that have not yet been replayed.
            var awaitingReplay = _replayBytes.ToArray();
            _replayBytes.Clear();
            foreach (var value in _retainedBytes) _replayBytes.Enqueue(value);
            foreach (var value in awaitingReplay) _replayBytes.Enqueue(value);
        }
        ResetText();
    }

    private void ClearRetainedInput()
    {
        _retainedBytes.Clear();
        _chunks.Clear();
        _undecodedBytes = 0;
        _consumedInChunk = 0;
        _opaqueTail = false;
    }

    private void EnsureDecoder(Encoding encoding)
    {
        var fallback = encoding.DecoderFallback;
        if (_decoder is not null && ReferenceEquals(encoding, _encoding) && ReferenceEquals(fallback, _fallback))
            return;

        ResetText();
        var maxCharsPerByte = encoding.GetMaxCharCount(1);
        if (_charBuffer.Length < maxCharsPerByte) _charBuffer = new char[maxCharsPerByte];
        _decoder = encoding.GetDecoder();
        _encoding = encoding;
        _fallback = fallback;
    }

    private void DecodeNextByte(Func<int> readByte)
    {
        var value = _replayBytes.TryDequeue(out var replay) ? replay : readByte();
        if (value < 0) throw new EndOfStreamException();
        Decode((byte)value, retain: true);
    }

    private void Decode(byte value, bool retain)
    {
        _byteBuffer[0] = value;
        _nextChar = 0;
        _decodedChars = 0;
        if (retain)
        {
            _retainedBytes.Enqueue(value);
            _undecodedBytes++;
        }
        _decodedChars = _decoder!.GetChars(_byteBuffer, 0, 1, _charBuffer, 0, flush: false);
        if (retain && _decodedChars > 0)
        {
            // Decoder fallback may emit characters and retain the same input byte for a new character.
            var opaqueTail = _undecodedBytes > 1 && DecoderHasPendingInput();
            _chunks.Enqueue(new DecodedChunk(_decodedChars, _undecodedBytes, opaqueTail));
            _undecodedBytes = 0;
        }
    }

    private bool DecoderHasPendingInput()
    {
        try { return _decoder!.GetCharCount([], 0, 0, flush: true) != 0; }
        catch (DecoderFallbackException) { return true; }
    }

    private bool TryReadCharacter(out char value)
    {
        if (_interruptedLine is { Text: { Length: > 0 } prefix })
        {
            value = prefix[_interruptedOffset++];
            if (_interruptedOffset == prefix.Length)
            {
                _interruptedLine = null;
                _interruptedOffset = 0;
            }
        }
        else if (_nextChar < _decodedChars)
        {
            value = _charBuffer[_nextChar++];
        }
        else
        {
            value = default;
            return false;
        }
        return true;
    }

    private void ConsumeCharacters(int count)
    {
        while (count > 0)
        {
            var chunk = _chunks.Peek();
            var consumed = Math.Min(count, chunk.Characters - _consumedInChunk);
            count -= consumed;
            _consumedInChunk += consumed;
            if (_consumedInChunk != chunk.Characters) continue;
            _chunks.Dequeue();
            for (var i = 0; i < chunk.Bytes; i++) _retainedBytes.Dequeue();
            _consumedInChunk = 0;
            _opaqueTail = chunk.HasOpaqueTail;
        }
    }

    private readonly record struct DecodedChunk(int Characters, int Bytes, bool HasOpaqueTail);

    private static int[] BuildDelimiterPrefixLengths(string delimiter)
    {
        var prefixLengths = new int[delimiter.Length];
        for (var i = 1; i < delimiter.Length; i++)
        {
            prefixLengths[i] = MatchDelimiterCharacter(delimiter, prefixLengths, prefixLengths[i - 1], delimiter[i]);
        }

        return prefixLengths;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchDelimiterCharacter(string delimiter, int[] prefixLengths, int matchedLength, char character)
    {
        while (matchedLength > 0)
        {
            if (delimiter[matchedLength] == character)
            {
                return matchedLength + 1;
            }

            // 保留已匹配部分中仍可作为分隔符开头的最长后缀。
            matchedLength = prefixLengths[matchedLength - 1];
        }

        return delimiter[0] == character ? 1 : 0;
    }
}
