using System.Runtime.CompilerServices;
using System.Text;

namespace SnowyRiver.IO.SerialPort;

internal sealed class SerialLineReader(Func<CancellationToken, ValueTask<int>> readByteAsync)
{
    private static readonly int[] SimpleDelimiterPrefixLengths = [0, 0];

    private readonly byte[] _byteBuffer = new byte[1];
    private char[] _charBuffer = [];
    private int _nextChar;
    private int _decodedChars;
    private Encoding? _encoding;
    private DecoderFallback? _fallback;
    private Decoder? _decoder;
    private string? _cachedDelimiter;
    private int[] _prefixLengths = SimpleDelimiterPrefixLengths;
    private (StringBuilder? Text, int MatchedLength)? _interruptedLine;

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
                Reset();
            }

            _prefixLengths = newLine.Length == 1 || newLine == "\r\n"
                ? SimpleDelimiterPrefixLengths
                : BuildDelimiterPrefixLengths(newLine);
            _cachedDelimiter = newLine;
        }

        var decoder = _decoder;
        if (decoder is null || !ReferenceEquals(encoding, _encoding) || !ReferenceEquals(fallback, _fallback))
        {
            Reset();
            var maxCharsPerByte = encoding.GetMaxCharCount(1);
            if (_charBuffer.Length < maxCharsPerByte)
            {
                _charBuffer = new char[maxCharsPerByte];
            }

            _decoder = decoder = encoding.GetDecoder();
            _encoding = encoding;
            _fallback = fallback;
        }

        var result = _interruptedLine?.Text ?? new StringBuilder();
        var discarding = _interruptedLine is { Text: null };
        var matchedLength = _interruptedLine?.MatchedLength ?? 0;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_nextChar == _decodedChars)
                {
                    var nextByte = await readByte(cancellationToken).ConfigureAwait(false);
                    if (nextByte < 0)
                    {
                        throw new EndOfStreamException();
                    }

                    _byteBuffer[0] = (byte)nextByte;
                    _nextChar = 0;
                    try
                    {
                        _decodedChars = decoder.GetChars(_byteBuffer, 0, 1, _charBuffer, 0, flush: false);
                    }
                    catch (DecoderFallbackException) when (discarding)
                    {
                        // A bad multibyte sequence can end at the first byte of the delimiter.
                        // Retry that byte with a clean decoder before continuing the discard.
                        decoder.Reset();
                        matchedLength = 0;
                        try
                        {
                            _decodedChars = decoder.GetChars(_byteBuffer, 0, 1, _charBuffer, 0, flush: false);
                        }
                        catch (DecoderFallbackException)
                        {
                            decoder.Reset();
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
                    _interruptedLine = matchedLength == newLine.Length ? null : (null, matchedLength);
                    break;
                }
                if (!discarding)
                    result.Append(_charBuffer, start, _nextChar - start);
                if (matchedLength == newLine.Length)
                {
                    _interruptedLine = null;
                    if (discarding)
                    {
                        discarding = false;
                        matchedLength = 0;
                        continue;
                    }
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
        catch
        {
            Reset();
            throw;
        }

        throw new InvalidDataException($"The serial line exceeded the configured limit of {maxLength} characters.");
    }

    public void Reset()
    {
        _nextChar = 0;
        _decodedChars = 0;
        _encoding = null;
        _fallback = null;
        _decoder = null;
        _interruptedLine = null;
    }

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
