using System.Buffers;
using System.Text;

namespace SnowyRiver.IO.SerialPort;

public class SerialPort : System.IO.Ports.SerialPort, ISerialPort
{
    private const string ReadTimeoutMessage = "The read operation timed out.";
    private const string WriteTimeoutMessage = "The write operation timed out.";
    private const string ClosingMessage = "The serial port is closing.";
    private SerialByteReader? _lineByteReader;
    private SerialLineReader? _lineReader; // 读行计数、缓冲区和解码器由 _ioLock 保护。
    private int _bufferedInputCount;

    private int _initialAsyncReadTimeoutMs;
    private int _initialAsyncWriteTimeoutMs;
    private readonly object _readTimeoutGate = new();
    private volatile bool _readTimeoutOverridden;
    private volatile bool _writeTimeoutOverridden;

    // 串口属于半双工的访问语义,且共享同一底层句柄,读写共用同一把锁,任意时刻只允许一个 IO 操作
    // 信号量随串口实例复用，支持关闭后重新打开。
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly object _writeGate = new();
    private CancellationTokenSource? _activeWrite;
    private int _closingThreadId;
    private int _pendingCloseCount;
    private long _connectionVersion;
    protected (string PortName, long RetryDeadline)? RecentClose { get; set; }

    private bool IsClosingOnCurrentThread => Volatile.Read(ref _closingThreadId) == Environment.CurrentManagedThreadId;
    internal bool IsCloseRequested => Volatile.Read(ref _pendingCloseCount) > 0;
    private long ConnectionVersion => Volatile.Read(ref _connectionVersion);

    // 非 Options 构造函数的默认超时值（毫秒）
    private const int DefaultReadTimeoutMs = 1000;
    private const int DefaultWriteTimeoutMs = 1000;
    // 贪心读取等待延迟（毫秒），用于等待后续数据到达一并读取
    private const int GreedyReadDelayMs = 10;
    // 轮询等待间隔（毫秒）
    private const int PollingIntervalMs = 1;
    private const int BlockingIoPollIntervalMs = 25;
    private const int CloseOutputIdleTimeoutMs = 250;
    private const int ReopenRetryWindowMs = 250;
    private const int ReopenRetryDelayMs = 10;

    /// <summary>
    /// 获取同步读取超时。赋值会应用于后续同步和异步读取。
    /// </summary>
    public new int ReadTimeout
    {
        get
        {
            lock (_readTimeoutGate)
            {
                return base.ReadTimeout;
            }
        }
        set
        {
            lock (_readTimeoutGate)
            {
                base.ReadTimeout = value;
                _readTimeoutOverridden = true;
            }
        }
    }

    /// <summary>
    /// 获取同步写入超时。赋值会应用于后续同步和异步写入。
    /// </summary>
    public new int WriteTimeout
    {
        get => base.WriteTimeout;
        set
        {
            base.WriteTimeout = value;
            _writeTimeoutOverridden = true;
        }
    }

    private int AsyncReadTimeoutMs => _readTimeoutOverridden ? ReadTimeout : _initialAsyncReadTimeoutMs;
    private int AsyncWriteTimeoutMs => _writeTimeoutOverridden ? base.WriteTimeout : _initialAsyncWriteTimeoutMs;

    public new int BytesToRead => base.BytesToRead + Volatile.Read(ref _bufferedInputCount);

    /// <summary>
    /// Maximum decoded line length, excluding the delimiter. Null disables the limit.
    /// An oversized line throws InvalidDataException. The next line read with the same encoding and delimiter
    /// skips its remainder through the delimiter.
    /// </summary>
    public int? MaxLineLength
    {
        get;
        set
        {
            if (value is int length) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
            field = value;
        }
    } = SerialPortOptions.DefaultMaxLineLength;

    /// <summary>
    /// 静态构造：确保非 Unicode 编码（如 GB2312）在首次使用 SerialPort 前已注册。
    /// </summary>
    static SerialPort()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    }

    public SerialPort()
    {
        InitializeDefaults();
    }

    public SerialPort(System.ComponentModel.IContainer container) : base(container)
    {
        InitializeDefaults();
    }

    public SerialPort(string portName) : base(portName)
    {
        InitializeDefaults();
    }

    public SerialPort(string portName, int baudRate) : base(portName, baudRate)
    {
        InitializeDefaults();
    }

    public SerialPort(string portName, int baudRate, System.IO.Ports.Parity parity) : base(portName, baudRate, parity)
    {
        InitializeDefaults();
    }

    public SerialPort(string portName, int baudRate, System.IO.Ports.Parity parity, int dataBits) : base(portName, baudRate, parity, dataBits)
    {
        InitializeDefaults();
    }

    public SerialPort(string portName, int baudRate, System.IO.Ports.Parity parity, int dataBits, System.IO.Ports.StopBits stopBits)
        : base(portName, baudRate, parity, dataBits, stopBits)
    {
        InitializeDefaults();
    }

    public SerialPort(SerialPortOptions options)
        : this(options.PortName, options, applySynchronousTimeouts: false)
    {
    }

    protected SerialPort(string portName, SerialPortOptions options, bool applySynchronousTimeouts)
        : base(portName, options.BaudRate, options.Parity, options.DataBits, options.StopBits)
    {
        // 异步读写使用 CancellationToken 计时。调用方也可为同步读写启用超时。
        var readTimeout = options.ReadTimeout;
        var writeTimeout = options.WriteTimeout;
        _initialAsyncReadTimeoutMs = readTimeout > 0 ? readTimeout : InfiniteTimeout;
        _initialAsyncWriteTimeoutMs = writeTimeout > 0 ? writeTimeout : InfiniteTimeout;
        base.ReadTimeout = applySynchronousTimeouts ? readTimeout : InfiniteTimeout;
        base.WriteTimeout = applySynchronousTimeouts ? writeTimeout : InfiniteTimeout;

        NewLine = options.NewLine;
        MaxLineLength = options.MaxLineLength;
        if (!string.IsNullOrEmpty(options.Encoding))
            Encoding = System.Text.Encoding.GetEncoding(options.Encoding);
        // 应用 SerialPortOptions 中的扩展配置
        Handshake = options.Handshake;
        RtsEnable = options.RtsEnable;
        DtrEnable = options.DtrEnable;
        if (options.ReadBufferSize > 0) ReadBufferSize = options.ReadBufferSize;
        if (options.WriteBufferSize > 0) WriteBufferSize = options.WriteBufferSize;
    }

    public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken = default)
    {
        var connectionVersion = ConnectionVersion;
        ValidateBufferRange(buffer, offset, count);
        cancellationToken.ThrowIfCancellationRequested();
        if (count == 0) return 0;

        using var timeoutSource = CreateTimeoutSource(AsyncReadTimeoutMs, cancellationToken);
        var operationToken = timeoutSource?.Token ?? cancellationToken;
        try
        {
            // 获取 IO 锁,串口不允许读写并发
            await WaitForIoAsync(operationToken).ConfigureAwait(false);
            try
            {
                ThrowIfConnectionChanged(connectionVersion);
                operationToken.ThrowIfCancellationRequested();
                var buffered = ReadBufferedBytes(buffer.AsSpan(offset, count));
                if (buffered > 0) return buffered;
                var availableBytes = await WaitForAvailableBytesAsync(1, connectionVersion, operationToken).ConfigureAwait(false);
                var waitForMoreBytes = availableBytes < count;
                if (waitForMoreBytes)
                {
                    // 贪心法，等待后续数据到达一并读取
                    try
                    {
                        await Task.Delay(GreedyReadDelayMs, operationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (HasTimedOut(timeoutSource, cancellationToken))
                    {
                        // 等数据时正好超时:按当前缓冲读出
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfCloseRequested();
                var readCount = Math.Min(waitForMoreBytes ? base.BytesToRead : availableBytes, count);
                if (readCount <= 0) throw new TimeoutException(ReadTimeoutMessage);

                // BytesToRead 包含 SerialPort 的内部缓冲，按同一来源读取当前可用字节。
                return base.Read(buffer, offset, readCount);
            }
            finally
            {
                ReleaseReadLock();
            }
        }
        catch (Exception ex) when (ex is (OperationCanceledException or IOException) &&
            HasTimedOut(timeoutSource, cancellationToken))
        {
            throw new TimeoutException(ReadTimeoutMessage, ex);
        }
    }

    /// <summary>
    /// 异步读取一行。超时或取消后，使用相同编码和分隔符的后续读行会接续已接收的数据。
    /// </summary>
    public async Task<string> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        var connectionVersion = ConnectionVersion;
        using var timeoutSource = CreateTimeoutSource(AsyncReadTimeoutMs, cancellationToken);
        var operationToken = timeoutSource?.Token ?? cancellationToken;
        try
        {
            await WaitForIoAsync(operationToken).ConfigureAwait(false);
            try
            {
                ThrowIfConnectionChanged(connectionVersion);
                _lineByteReader?.ResetAvailableBytes();
                return await LineReader.ReadAsync(Encoding, NewLine, operationToken, maxLength: MaxLineLength).ConfigureAwait(false);
            }
            finally
            {
                ReleaseReadLock();
            }
        }
        catch (Exception ex) when (ex is (OperationCanceledException or IOException) &&
            HasTimedOut(timeoutSource, cancellationToken))
        {
            throw new TimeoutException(ReadTimeoutMessage, ex);
        }
    }

    // ===== 以下同步方法均使用 _ioLock 保护，确保与异步操作互斥 =====

    /// <summary>
    /// [线程安全] 读取指定数量的字节到缓冲区，与异步读写操作互斥。
    /// </summary>
    public new int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferRange(buffer, offset, count);
        return ReadInterruptibly(() =>
        {
            var buffered = ReadBufferedBytes(buffer.AsSpan(offset, count));
            return buffered > 0 ? buffered : base.Read(buffer, offset, count);
        });
    }

    /// <summary>
    /// [线程安全] 读取指定数量的字符到缓冲区，与异步读写操作互斥。
    /// </summary>
    public new int Read(char[] buffer, int offset, int count)
    {
        ValidateBufferRange(buffer, offset, count);
        return ReadCharacters(buffer.AsSpan(offset, count));
    }

    /// <summary>
    /// [线程安全] 读取一个字节，与异步读写操作互斥。
    /// </summary>
    public new int ReadByte() => ReadInterruptibly(() =>
    {
        Span<byte> buffer = stackalloc byte[1];
        return ReadBufferedBytes(buffer) > 0 ? buffer[0] : base.ReadByte();
    });

    /// <summary>
    /// [线程安全] 读取一个字符，与异步读写操作互斥。
    /// </summary>
    public new int ReadChar()
    {
        Span<char> buffer = stackalloc char[1];
        ReadCharacters(buffer);
        return buffer[0];
    }

    /// <summary>
    /// [线程安全] 读取当前缓冲区中所有可用的数据，与异步读写操作互斥。
    /// </summary>
    public new string ReadExisting()
    {
        WaitForConnectionIo();
        try
        {
            ThrowIfClosed();
            var available = GetAvailableBytes();
            return LineReader.ReadExisting(Encoding, () =>
            {
                available--;
                return ReadLineByte();
            }, () => available > 0);
        }
        finally
        {
            ReleaseReadLock();
        }
    }

    /// <summary>
    /// [线程安全] 读取一行（直到 NewLine）。关闭串口会中断正在等待输入的读取。
    /// 超时后，使用相同编码和分隔符继续读行会接续已接收的数据。
    /// </summary>
    public new string ReadLine() => ReadTo(NewLine);

    /// <summary>
    /// [线程安全] 读取直到指定分隔符。关闭串口会中断正在等待输入的读取。
    /// 超时后，使用相同编码和分隔符继续读取会接续已接收的数据。
    /// </summary>
    public new string ReadTo(string value)
    {
        WaitForConnectionIo();
        try
        {
            ArgumentException.ThrowIfNullOrEmpty(value);

            var timeout = ReadTimeout;
            var deadline = timeout == InfiniteTimeout ? long.MaxValue : Environment.TickCount64 + timeout;
            var byteReader = new SerialByteReader(
                _ => ValueTask.FromResult(WaitForAvailableBytes(deadline)),
                () =>
                {
                    ThrowIfCloseRequested();
                    if (timeout > 0 && Environment.TickCount64 > deadline)
                        throw new TimeoutException(ReadTimeoutMessage);

                    return base.ReadByte();
                });
            // The synchronous byte source waits on this thread and completes each ValueTask inline.
            return LineReader.ReadAsync(Encoding, value, CancellationToken.None, byteReader.ReadByteAsync, MaxLineLength)
                .GetAwaiter().GetResult();
        }
        finally
        {
            ReleaseReadLock();
        }
    }

    /// <summary>
    /// [线程安全] 写入字节数组，与异步读写操作互斥。
    /// </summary>
    public new void Write(byte[] buffer, int offset, int count)
    {
        WaitForConnectionIo();
        try
        {
            ValidateBufferRange(buffer, offset, count);
            WriteSynchronously(buffer, offset, count);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// [线程安全] 写入字符串，与异步读写操作互斥。
    /// </summary>
    public new void Write(string? text) => WriteText(text.AsSpan(), appendNewLine: false);

    /// <summary>
    /// [线程安全] 写入字符数组，与异步读写操作互斥。
    /// </summary>
    public new void Write(char[] buffer, int offset, int count)
    {
        ValidateBufferRange(buffer, offset, count);
        WriteText(buffer.AsSpan(offset, count), appendNewLine: false);
    }

    /// <summary>
    /// [线程安全] 写入一行（附加 NewLine），与异步读写操作互斥。
    /// </summary>
    public new void WriteLine(string? text) => WriteText(text.AsSpan(), appendNewLine: true);

    /// <summary>
    /// [线程安全] 清空接收缓冲区，与异步读写操作互斥。
    /// </summary>
    public new void DiscardInBuffer()
    {
        WaitForConnectionIo();
        try
        {
            base.DiscardInBuffer();
            _lineReader?.Reset();
            Volatile.Write(ref _bufferedInputCount, 0);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// [线程安全] 清空发送缓冲区，与异步读写操作互斥。
    /// </summary>
    public new void DiscardOutBuffer()
    {
        WaitForConnectionIo();
        try
        {
            base.DiscardOutBuffer();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// [线程安全] 打开串口连接，与异步读写操作互斥。
    /// </summary>
    public new void Open()
    {
        WaitForIo();
        try
        {
            var retryDeadline = RecentClose is { } closedPort &&
                string.Equals(PortName, closedPort.PortName, StringComparison.OrdinalIgnoreCase)
                    ? closedPort.RetryDeadline : 0;
            while (true)
            {
                ThrowIfCloseRequested();
                try
                {
                    base.Open();
                    Interlocked.Increment(ref _connectionVersion);
                    RecentClose = null;
                    return;
                }
                catch (UnauthorizedAccessException) when (Environment.TickCount64 < retryDeadline)
                {
                    // Windows may still be releasing the handle of the port that just closed.
                    Thread.Sleep(ReopenRetryDelayMs);
                }
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// [线程安全] 中断等待中的读取和写入，然后关闭串口连接。
    /// </summary>
    public new void Close()
    {
        base.Close();
    }

    private SerialLineReader LineReader => _lineReader ??= new SerialLineReader(ReadLineByteAsync);

    private int ReadBufferedBytes(Span<byte> destination)
    {
        if (destination.IsEmpty || _lineReader is null) return 0;
        _lineReader.PrepareByteRead();
        return _lineReader.ReadBufferedBytes(destination);
    }

    private int ReadCharacters(Span<char> destination)
    {
        WaitForConnectionIo();
        try
        {
            ThrowIfClosed();
            var timeout = ReadTimeout;
            var deadline = timeout == InfiniteTimeout ? long.MaxValue : Environment.TickCount64 + timeout;
            return LineReader.ReadCharacters(Encoding, destination, () =>
            {
                WaitForAvailableBytes(deadline);
                return ReadLineByte();
            }, () => GetAvailableBytes() > 0);
        }
        finally
        {
            ReleaseReadLock();
        }
    }

    private void ReleaseReadLock()
    {
        Volatile.Write(ref _bufferedInputCount, _lineReader?.BufferedByteCount ?? 0);
        _ioLock.Release();
    }

    private int ReadInterruptibly(Func<int> read)
    {
        WaitForConnectionIo();
        try
        {
            var timeout = ReadTimeout;
            var deadline = timeout == InfiniteTimeout ? long.MaxValue : Environment.TickCount64 + timeout;
            while (true)
            {
                ThrowIfCloseRequested();
                var slice = (int)Math.Clamp(deadline - Environment.TickCount64, 0, BlockingIoPollIntervalMs);
                try
                {
                    return ReadWithTimeout(read, slice);
                }
                catch (TimeoutException)
                {
                    ThrowIfCloseRequested();
                    if (Environment.TickCount64 >= deadline)
                        throw;
                }
            }
        }
        finally
        {
            ReleaseReadLock();
        }
    }

    private int ReadWithTimeout(Func<int> read, int timeout)
    {
        lock (_readTimeoutGate)
        {
            var configuredTimeout = base.ReadTimeout;
            if (configuredTimeout == timeout)
                return read();

            // Keep the runtime's byte buffer and Decoder intact between timed read attempts.
            base.ReadTimeout = timeout;
            try
            {
                return read();
            }
            finally
            {
                base.ReadTimeout = configuredTimeout;
            }
        }
    }

    private void WriteText(ReadOnlySpan<char> text, bool appendNewLine)
    {
        WaitForConnectionIo();
        try
        {
            if (!IsOpen) throw new InvalidOperationException("Serial port is not open.");
            if (text.IsEmpty && !appendNewLine) return;

            var encoding = Encoding;
            var newLine = appendNewLine ? NewLine : string.Empty;
            var buffer = ArrayPool<byte>.Shared.Rent(encoding.GetMaxByteCount(checked(text.Length + newLine.Length)));
            try
            {
                var count = appendNewLine
                    ? EncodeLine(encoding, text, newLine, buffer)
                    : encoding.GetBytes(text, buffer);
                WriteSynchronously(buffer, 0, count);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private void WriteSynchronously(byte[] buffer, int offset, int count)
    {
        if (!IsOpen) throw new InvalidOperationException("Serial port is not open.");
        if (count == 0) return;

        using var closeCancellation = BeginActiveWrite();
        var closeToken = closeCancellation.Token;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                base.Write(buffer, offset, count);
            }
            else
            {
                using var timeout = CreateTimeoutSource(base.WriteTimeout, closeToken);
                try
                {
                    BaseStream.WriteAsync(buffer, offset, count, timeout?.Token ?? closeToken).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException ex) when (HasTimedOut(timeout, closeToken))
                {
                    throw new TimeoutException(WriteTimeoutMessage, ex);
                }
            }

            closeToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (closeToken.IsCancellationRequested &&
            ex is (OperationCanceledException or IOException or TimeoutException))
        {
            throw new InvalidOperationException(ClosingMessage, ex);
        }
        finally
        {
            EndActiveWrite();
        }
    }

    /// <summary>
    /// 异步写入指定的字节。取消、超时或关闭串口会中断等待中的写入。
    /// </summary>
    public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken = default)
        => WriteAsync(buffer, offset, count, ConnectionVersion, cancellationToken);

    private async Task WriteAsync(byte[] buffer, int offset, int count, long connectionVersion,
        CancellationToken cancellationToken)
    {
        ValidateBufferRange(buffer, offset, count);
        cancellationToken.ThrowIfCancellationRequested();
        if (count == 0) return;

        using var timeoutSource = CreateTimeoutSource(AsyncWriteTimeoutMs, cancellationToken);
        var operationToken = timeoutSource?.Token ?? cancellationToken;

        try
        {
            // 获取 IO 锁,串口不允许读写并发
            await WaitForIoAsync(operationToken).ConfigureAwait(false);
            try
            {
                operationToken.ThrowIfCancellationRequested();
                ThrowIfConnectionChanged(connectionVersion);
                await WriteToPortAsync(buffer, offset, count, operationToken).ConfigureAwait(false);
            }
            finally
            {
                _ioLock.Release();
            }
        }
        catch (Exception ex) when (ex is (OperationCanceledException or IOException) &&
            HasTimedOut(timeoutSource, cancellationToken))
        {
            throw new TimeoutException(WriteTimeoutMessage, ex);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested &&
            ex.CancellationToken != cancellationToken)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
    }

    internal virtual async Task WriteToPortAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        if (!IsOpen) throw new InvalidOperationException("Serial port is not open.");

        using var closeCancellation = BeginActiveWrite();
        var closeToken = closeCancellation.Token;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                await WriteWithWindowsCancellationAsync(buffer, offset, count, cancellationToken, closeToken)
                    .ConfigureAwait(false);
            }
            else
            {
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closeToken);
                await BaseStream.WriteAsync(buffer, offset, count, operation.Token).ConfigureAwait(false);
            }

            closeToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (closeToken.IsCancellationRequested &&
            ex is (OperationCanceledException or IOException or TimeoutException))
        {
            throw new InvalidOperationException(ClosingMessage, ex);
        }
        finally
        {
            EndActiveWrite();
        }
    }

    private async Task WriteWithWindowsCancellationAsync(byte[] buffer, int offset, int count,
        CancellationToken cancellationToken, CancellationToken closeToken)
    {
        closeToken.ThrowIfCancellationRequested();
        var pendingWrite = BaseStream.WriteAsync(buffer, offset, count, cancellationToken);
        try
        {
            await pendingWrite.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                lock (_writeGate)
                {
                    // The close path aborts the driver write when it owns cancellation.
                    if (!closeToken.IsCancellationRequested && !pendingWrite.IsCompleted)
                        base.DiscardOutBuffer();
                }
            }
            finally
            {
                // Keep the I/O lock and buffer until the driver has completed the aborted write.
                try
                {
                    await pendingWrite.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // Report the caller's cancellation or deadline after observing the driver's completion.
                }
            }

            throw;
        }
    }

    public async Task WriteLineAsync(string text, CancellationToken cancellationToken = default)
    {
        var connectionVersion = ConnectionVersion;
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();

        var encoding = Encoding;
        var newLine = NewLine;
        var maxByteCount = encoding.GetMaxByteCount(checked(text.Length + newLine.Length));
        var rented = ArrayPool<byte>.Shared.Rent(maxByteCount);

        try
        {
            var written = EncodeLine(encoding, text, newLine, rented);
            await WriteAsync(rented, 0, written, connectionVersion, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static int EncodeLine(Encoding encoding, ReadOnlySpan<char> text, ReadOnlySpan<char> newLine,
        Span<byte> destination)
    {
        const int MaxStackCharacters = 256;
        var length = checked(text.Length + newLine.Length);
        var rented = length > MaxStackCharacters ? ArrayPool<char>.Shared.Rent(length) : null;
        Span<char> line = rented is null ? stackalloc char[length] : rented.AsSpan(0, length);

        try
        {
            text.CopyTo(line);
            newLine.CopyTo(line[text.Length..]);
            return encoding.GetBytes(line, destination);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    protected Task WaitToReadAsync(int count, CancellationToken cancellationToken = default) =>
        WaitForAvailableBytesAsync(count, ConnectionVersion, cancellationToken).AsTask();

    private int WaitForAvailableBytes(long deadline)
    {
        while (true)
        {
            ThrowIfCloseRequested();

            var availableBytes = GetAvailableBytes();
            if (availableBytes > 0)
                return availableBytes;
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException(ReadTimeoutMessage);

            Thread.Sleep(PollingIntervalMs);
        }
    }

    private ValueTask<int> ReadLineByteAsync(CancellationToken cancellationToken)
    {
        var reader = _lineByteReader ??= new SerialByteReader(
            token => WaitForAvailableBytesAsync(1, ConnectionVersion, token), ReadLineByte);
        return reader.ReadByteAsync(cancellationToken);
    }

    private int ReadLineByte()
    {
        ThrowIfCloseRequested();
        return base.ReadByte();
    }

    private async ValueTask<int> WaitForAvailableBytesAsync(int count, long connectionVersion,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            ThrowIfConnectionChanged(connectionVersion);

            var availableBytes = GetAvailableBytes();
            if (availableBytes >= count)
            {
                ThrowIfConnectionChanged(connectionVersion);
                return availableBytes;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(PollingIntervalMs, cancellationToken).ConfigureAwait(false);
        }
    }

    internal virtual int GetAvailableBytes()
    {
        ThrowIfClosed();
        return base.BytesToRead;
    }

    private void ThrowIfClosed()
    {
        if (!IsOpen) throw new InvalidOperationException("Serial port is not open.");
    }

    private static CancellationTokenSource? CreateTimeoutSource(int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        if (timeoutMilliseconds == InfiniteTimeout)
        {
            return null;
        }

        var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeoutMilliseconds);
        return timeoutSource;
    }

    private static bool HasTimedOut(CancellationTokenSource? timeoutSource, CancellationToken cancellationToken) =>
        timeoutSource is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested;

    private static void ValidateBufferRange<T>(T[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > buffer.Length - offset)
        {
            throw new ArgumentException("The offset and count exceed the length of the buffer.");
        }
    }

    private void WaitForIo()
    {
        ThrowIfClosingOnCurrentThread();
        _ioLock.Wait();
    }

    private Task WaitForIoAsync(CancellationToken cancellationToken)
    {
        ThrowIfClosingOnCurrentThread();
        return _ioLock.WaitAsync(cancellationToken);
    }

    private void WaitForConnectionIo()
    {
        var connectionVersion = ConnectionVersion;
        WaitForIo();
        if (!IsCurrentConnection(connectionVersion))
        {
            _ioLock.Release();
            throw new InvalidOperationException(ClosingMessage);
        }
    }

    private bool IsCurrentConnection(long connectionVersion)
        => !IsCloseRequested && connectionVersion == ConnectionVersion;

    private void ThrowIfConnectionChanged(long connectionVersion)
    {
        if (!IsCurrentConnection(connectionVersion))
        {
            throw new InvalidOperationException(ClosingMessage);
        }
    }

    private void ThrowIfCloseRequested()
    {
        if (IsCloseRequested)
        {
            throw new InvalidOperationException(ClosingMessage);
        }
    }

    private void ThrowIfClosingOnCurrentThread()
    {
        if (IsClosingOnCurrentThread)
        {
            throw new InvalidOperationException(ClosingMessage);
        }
    }

    private CancellationTokenSource BeginActiveWrite()
    {
        lock (_writeGate)
        {
            ThrowIfCloseRequested();
            return _activeWrite = new CancellationTokenSource();
        }
    }

    private void EndActiveWrite()
    {
        lock (_writeGate)
        {
            _activeWrite = null;
        }
    }

    private void WaitForIoToClose()
    {
        while (!_ioLock.Wait(BlockingIoPollIntervalMs))
        {
            lock (_writeGate)
            {
                if (_activeWrite is not { } write) continue;

                write.Cancel();
                if (OperatingSystem.IsWindows() && IsOpen)
                {
                    // PurgeComm aborts a pending native write without resending bytes.
                    base.DiscardOutBuffer();
                }
            }
        }
    }

    private void DrainOutputBeforeClose()
    {
        var queuedBytes = BytesToWrite;
        var idleDeadline = Environment.TickCount64 + CloseOutputIdleTimeoutMs;
        while (queuedBytes > 0)
        {
            if (Environment.TickCount64 >= idleDeadline)
            {
                // The runtime's close flush can wait indefinitely under flow control.
                base.DiscardOutBuffer();
                return;
            }

            Thread.Sleep(PollingIntervalMs);
            var remaining = BytesToWrite;
            if (remaining < queuedBytes)
                idleDeadline = Environment.TickCount64 + CloseOutputIdleTimeoutMs;

            queuedBytes = remaining;
        }
    }

    /// <summary>
    /// 为非 Options 构造函数设置默认超时值，确保 ReadAsync/WriteAsync 超时机制正常工作。
    /// </summary>
    private void InitializeDefaults()
    {
        base.ReadTimeout = InfiniteTimeout;
        base.WriteTimeout = InfiniteTimeout;
        _initialAsyncReadTimeoutMs = DefaultReadTimeoutMs;
        _initialAsyncWriteTimeoutMs = DefaultWriteTimeoutMs;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(false);
            return;
        }

        // Close 和 Dispose 都进入这里，Disposed 回调可能在同一线程再次关闭。
        if (IsClosingOnCurrentThread)
        {
            return;
        }

        // 通知仍持有读写锁、等待输入的读操作先退出。
        Interlocked.Increment(ref _pendingCloseCount);
        var lockTaken = false;
        try
        {
            WaitForIoToClose();
            lockTaken = true;
            Interlocked.Increment(ref _connectionVersion);
            Volatile.Write(ref _closingThreadId, Environment.CurrentManagedThreadId);
            _lineReader?.Reset();
            Volatile.Write(ref _bufferedInputCount, 0);
            var closedPortName = OperatingSystem.IsWindows() && IsOpen ? PortName : null;
            try
            {
                if (IsOpen)
                {
                    // Clear the runtime's cached bytes as well as the driver's receive buffer.
                    base.DiscardInBuffer();
                    DrainOutputBeforeClose();
                }
            }
            finally
            {
                base.Dispose(true);
            }
            if (closedPortName is not null)
            {
                RecentClose = (closedPortName, Environment.TickCount64 + ReopenRetryWindowMs);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _pendingCloseCount);
            if (lockTaken)
            {
                Volatile.Write(ref _closingThreadId, 0);
                _ioLock.Release();
            }
        }
    }
}
