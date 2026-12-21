namespace SnowyRiver.IO.SerialPort.Tests;

public class SerialPortTests
{
    [Theory]
    [InlineData("existing")]
    [InlineData("characters")]
    [InlineData("line")]
    public async Task StrictDecodingFailureKeepsUnreturnedInputForByteReads(string operation)
    {
        byte[] input = [(byte)'A', 0xff, (byte)'B'];
        var encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        using var source = new MemoryStream(input);
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<System.Text.DecoderFallbackException>(async () =>
        {
            switch (operation)
            {
                case "existing":
                    reader.ReadExisting(encoding, source.ReadByte, () => source.Position < source.Length);
                    break;
                case "characters":
                    reader.ReadCharacters(encoding, new char[2], source.ReadByte, () => source.Position < source.Length);
                    break;
                default:
                    await reader.ReadAsync(encoding, "\n", token);
                    break;
            }
        });

        reader.PrepareByteRead();
        var replayed = new byte[2];
        Assert.Equal(replayed.Length, reader.ReadBufferedBytes(replayed));
        Assert.Equal(input[..2], replayed);
        Assert.Equal('B', source.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransportTimeoutDuringTextReadKeepsByteAndCharacterPositionsAligned(bool readExisting)
    {
        using var source = new MemoryStream("AB"u8.ToArray());
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));
        var encoding = System.Text.Encoding.UTF8;
        var characters = new char[2];
        var injectTimeout = true;

        Assert.Throws<TimeoutException>(() =>
        {
            if (readExisting)
                reader.ReadExisting(encoding, ReadByte, HasBytes);
            else
                reader.ReadCharacters(encoding, characters, ReadByte, HasBytes);
        });

        injectTimeout = false;
        Assert.Equal("B", reader.ReadExisting(encoding, ReadByte, HasBytes));
        reader.PrepareByteRead();
        Assert.Equal(0, reader.ReadBufferedBytes(new byte[1]));

        int ReadByte() => injectTimeout && source.Position == 1 ? throw new TimeoutException() : source.ReadByte();
        bool HasBytes() => source.Position < source.Length;
    }

    [Fact]
    public async Task OversizeDiscardSurvivesFramingChangesAndInvalidByteSequences()
    {
        var token = TestContext.Current.CancellationToken;
        using var source = new MemoryStream([.. "12345"u8, 0xe2, .. "\r\nOK\r\n"u8]);
        var encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(encoding, "\r\n", token, maxLength: 4));
        Assert.Equal(5, source.Position);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(encoding, "\n", token, maxLength: 4));
        Assert.Equal(5, source.Position);
        Assert.Equal("OK", await reader.ReadAsync(encoding, "\r\n", token, maxLength: 4));
    }

    [Fact]
    public async Task OversizedLineIsReportedBeforeTheDelimiterAndTheNextLineCanBeRead()
    {
        var token = TestContext.Current.CancellationToken;
        using var source = new MemoryStream("123456\r\n1234\r\nOK\r\n"u8.ToArray());
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAsync(System.Text.Encoding.ASCII, "\r\n", token, maxLength: 4));
        Assert.Equal(5, source.Position);
        Assert.Equal("1234", await reader.ReadAsync(System.Text.Encoding.ASCII, "\r\n", token, maxLength: 4));
        Assert.Equal("OK", await reader.ReadAsync(System.Text.Encoding.ASCII, "\r\n", token, maxLength: 4));
    }

    [Fact]
    public async Task TimingOutWhileSkippingAnOversizedLineKeepsTheDiscardState()
    {
        var token = TestContext.Current.CancellationToken;
        using var source = new MemoryStream("123456\r\nOK\r\n"u8.ToArray());
        var allowRemainingBytes = false;
        var reader = new SerialLineReader(_ => !allowRemainingBytes && source.Position == 7
            ? ValueTask.FromException<int>(new TimeoutException()) : ValueTask.FromResult(source.ReadByte()));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAsync(System.Text.Encoding.ASCII, "\r\n", token, maxLength: 4));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            reader.ReadAsync(System.Text.Encoding.ASCII, "\r\n", token, maxLength: 4));
        allowRemainingBytes = true;
        Assert.Equal("OK", await reader.ReadAsync(System.Text.Encoding.ASCII, "\r\n", token, maxLength: 4));
    }

    [Fact]
    public async Task CloseIsRepeatableAndKeepsThePortUsable()
    {
        using var port = new SerialPort();

        port.Close();
        ((ISerialPort)port).Close();

        Assert.False(port.IsOpen);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => port.ReadLineAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IoWaitsForTheCloseOrDisposePath(bool dispose, bool write)
    {
        using var port = new SerialPort(new SerialPortOptions
        {
            PortName = "COM1",
            ReadTimeout = System.IO.Ports.SerialPort.InfiniteTimeout,
            WriteTimeout = System.IO.Ports.SerialPort.InfiniteTimeout
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var finishClosing = new ManualResetEventSlim();
        var closingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) =>
        {
            closingStarted.TrySetResult();
            finishClosing.Wait(deadline.Token);
        };
        port.Disposed += handler;

        Action close = dispose ? ((IDisposable)port).Dispose : ((System.IO.Ports.SerialPort)port).Close;
        var closing = Task.Run(close, deadline.Token);
        Task io;
        try
        {
            await closingStarted.Task.WaitAsync(deadline.Token);
            io = write ? port.WriteAsync(new byte[1], 0, 1, deadline.Token) : port.ReadLineAsync(deadline.Token);
            Assert.False(io.IsCompleted);
        }
        finally
        {
            finishClosing.Set();
            try
            {
                await closing.WaitAsync(deadline.Token);
            }
            finally
            {
                port.Disposed -= handler;
            }
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => io.WaitAsync(deadline.Token));
    }

    [Fact]
    public async Task DisposedHandlerCanCloseAgainAndGetsAnErrorForSynchronousIo()
    {
        var port = new SerialPort();
        var calls = 0;
        port.Disposed += (_, _) =>
        {
            Assert.Equal(1, ++calls);
            Assert.Throws<InvalidOperationException>(() => port.ReadByte());
            port.Close();
        };

        var cancellationToken = TestContext.Current.CancellationToken;
        await Task.Run(port.Close, cancellationToken).WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);

        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClosingReleasesAnAsyncReadWaitingForInput(bool readLine, bool dispose)
    {
        using var port = new IdleSerialPort();
        using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        Task read = readLine
            ? port.ReadLineAsync(readCancellation.Token)
            : port.ReadAsync(new byte[1], 0, 1, readCancellation.Token);
        Action close = dispose ? port.Dispose : port.Close;
        Task? closing = null;

        try
        {
            await port.WaitingForInput.Task.WaitAsync(deadline.Token);
            closing = Task.Run(close, deadline.Token);
            await closing.WaitAsync(TimeSpan.FromSeconds(2), deadline.Token);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => read.WaitAsync(deadline.Token));
            Assert.Equal("The serial port is closing.", error.Message);
            Assert.False(readCancellation.IsCancellationRequested);
        }
        finally
        {
            readCancellation.Cancel();
            if (closing is not null)
            {
                await closing.WaitAsync(deadline.Token);
            }
        }
    }

    [Fact]
    public void SynchronousReadLineUsesTheConfiguredTimeout()
    {
        using var port = new IdleSerialPort { ReadTimeout = 0 };

        Assert.Throws<TimeoutException>(() => port.ReadLine());
        Assert.Equal(0, port.ReadTimeout);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClosingReleasesASynchronousDelimitedRead(bool readTo, bool dispose)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        using var port = new IdleSerialPort(token);
        var read = Task.Run(() => readTo ? port.ReadTo("<END>") : port.ReadLine(), token);

        await port.WaitingForInput.Task.WaitAsync(token);
        Assert.False(read.IsCompleted);
        Action close = dispose ? port.Dispose : port.Close;
        await Task.Run(close, token).WaitAsync(TimeSpan.FromSeconds(2), token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => read.WaitAsync(token));
        Assert.Equal("The serial port is closing.", error.Message);
    }

    [Fact]
    public async Task ByteReadCanResumeAfterACharacterReadConsumesPartOfATimedOutLine()
    {
        var encoding = System.Text.Encoding.UTF8;
        var input = encoding.GetBytes("A甲😀");
        var cutoff = input.Length - 2;
        using var source = new MemoryStream(input);
        var reader = new SerialLineReader(_ => source.Position == cutoff
            ? ValueTask.FromException<int>(new TimeoutException())
            : ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync(encoding, "\n", token));
        var characters = new char[1];
        Assert.Equal(1, reader.ReadCharacters(encoding, characters, source.ReadByte, () => false));
        Assert.Equal('A', characters[0]);

        reader.PrepareByteRead();
        var remainder = new byte[cutoff - 1];
        Assert.Equal(remainder.Length, reader.ReadBufferedBytes(remainder));
        Assert.Equal(input[1..cutoff], remainder);
        Assert.Equal(0, reader.ReadBufferedBytes(remainder));
    }

    [Fact]
    public async Task LineReadCanResumeAfterCharacterReadConsumesTheStartOfItsBufferedDelimiter()
    {
        var encoding = System.Text.Encoding.ASCII;
        using var source = new MemoryStream("aababaab"u8.ToArray());
        var canRead = false;
        var reader = new SerialLineReader(_ => source.Position == 2 && !canRead
            ? ValueTask.FromException<int>(new TimeoutException())
            : ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync(encoding, "aab", token));
        var characters = new char[1];
        Assert.Equal(1, reader.ReadCharacters(encoding, characters, source.ReadByte, () => false));
        Assert.Equal('a', characters[0]);

        canRead = true;
        Assert.Equal("abab", await reader.ReadAsync(encoding, "aab", token));
    }

    [Fact]
    public async Task ReadLineDoesNotConsumeBytesFromTheNextLine()
    {
        var encoding = System.Text.Encoding.UTF8;
        using var source = new MemoryStream(encoding.GetBytes("甲😀\r\n乙\r\n"));
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));

        var first = await reader.ReadAsync(encoding, "\r\n", TestContext.Current.CancellationToken);
        var second = await reader.ReadAsync(encoding, "\r\n", TestContext.Current.CancellationToken);

        Assert.Equal("甲😀", first);
        Assert.Equal("乙", second);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task QueuedAsyncWriteDoesNotReachThePortDuringClose(bool writeLine, bool dispose)
    {
        using var port = new PausedWriteSerialPort();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var activeWrite = port.WriteAsync(new byte[1], 0, 1, token);
        Task queuedWrite;
        Task closing;

        try
        {
            await port.WriteStarted.Task.WaitAsync(token);
            queuedWrite = writeLine ? port.WriteLineAsync("queued", token) : port.WriteAsync(new byte[1], 0, 1, token);
            Assert.False(queuedWrite.IsCompleted);

            Action close = dispose ? port.Dispose : port.Close;
            closing = Task.Run(close, token);
            while (!port.IsCloseRequested)
            {
                await Task.Delay(1, token);
            }

            Assert.False(closing.IsCompleted);
        }
        finally
        {
            port.CompleteFirstWrite.SetResult();
        }

        await activeWrite.WaitAsync(token);
        await closing.WaitAsync(token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => queuedWrite.WaitAsync(token));
        Assert.Equal("The serial port is closing.", error.Message);
        Assert.Equal(1, port.WritesStarted);
    }

    [Theory]
    [InlineData(16, 1, 2)]
    [InlineData(2, 3, 5)]
    public async Task ReadLineReusesKnownAvailableBytesWithoutReadingAhead(int burstLength, int firstLineQueries,
        int totalQueries)
    {
        var encoding = System.Text.Encoding.UTF8;
        using var source = new MemoryStream(encoding.GetBytes("abcd\nef\n"));
        var availabilityQueries = 0;
        var bytes = new SerialByteReader(_ =>
        {
            availabilityQueries++;
            return ValueTask.FromResult((int)Math.Min(burstLength, source.Length - source.Position));
        }, source.ReadByte);
        var reader = new SerialLineReader(bytes.ReadByteAsync);
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("abcd", await reader.ReadAsync(encoding, "\n", token));
        Assert.Equal(5, source.Position);
        Assert.Equal(firstLineQueries, availabilityQueries);

        bytes.ResetAvailableBytes();
        Assert.Equal("ef", await reader.ReadAsync(encoding, "\n", token));
        Assert.Equal(source.Length, source.Position);
        Assert.Equal(totalQueries, availabilityQueries);
    }

    [Fact]
    public async Task ReadByteHonorsCancellationEvenWhenBytesAreAlreadyAvailable()
    {
        using var source = new MemoryStream([(byte)'A', (byte)'B']);
        var bytes = new SerialByteReader(_ => ValueTask.FromResult(2), source.ReadByte);
        var token = TestContext.Current.CancellationToken;
        Assert.Equal('A', await bytes.ReadByteAsync(token));

        var canceled = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bytes.ReadByteAsync(canceled).AsTask());

        Assert.Equal(canceled, error.CancellationToken);
        Assert.Equal(1, source.Position);
        Assert.Equal('B', await bytes.ReadByteAsync(token));
    }

    [Fact]
    public async Task ReadLineHandlesOverlappingMultibyteDelimiterPrefixesOnLongLines()
    {
        var encoding = System.Text.Encoding.UTF8;
        var delimiter = new string('甲', 128) + "乙";
        var line = new string('甲', 16_384);
        using var source = new MemoryStream(encoding.GetBytes(line + delimiter + delimiter + "下一行" + delimiter));
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        Assert.Equal(line, await reader.ReadAsync(encoding, delimiter, token));
        Assert.Equal(encoding.GetByteCount(line) + encoding.GetByteCount(delimiter), source.Position);
        Assert.Empty(await reader.ReadAsync(encoding, delimiter, token));
        Assert.Equal("下一行", await reader.ReadAsync(encoding, delimiter, token));
    }

    [Fact]
    public async Task ReadLineMatchesTheFirstDelimiterWithinADecoderOutput()
    {
        var encoding = (System.Text.Encoding)System.Text.Encoding.UTF8.Clone();
        encoding.DecoderFallback = new System.Text.DecoderReplacementFallback("aba");
        using var source = new MemoryStream([0xff, (byte)'b', (byte)'Z', (byte)'a', (byte)'b']);
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        Assert.Empty(await reader.ReadAsync(encoding, "ab", token));
        Assert.Equal(1, source.Position);
        Assert.Empty(await reader.ReadAsync(encoding, "ab", token));
        Assert.Equal(2, source.Position);
        Assert.Equal("Z", await reader.ReadAsync(encoding, "ab", token));
    }

    [Fact]
    public async Task ReadLineUsesBufferedCharactersBeforeReadingMoreBytes()
    {
        var encoding = (System.Text.Encoding)System.Text.Encoding.UTF8.Clone();
        encoding.DecoderFallback = new System.Text.DecoderReplacementFallback("甲\n乙\n丙");
        using var source = new MemoryStream([0xff, (byte)'\n']);
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("甲", await reader.ReadAsync(encoding, "\n", token));
        Assert.Equal(1, source.Position);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync(encoding, "\n", new CancellationToken(canceled: true)));
        Assert.Equal("乙", await reader.ReadAsync(encoding, "\n", token));
        Assert.Equal(1, source.Position);

        Assert.Equal("丙", await reader.ReadAsync(encoding, "\n", token));
        Assert.Equal(2, source.Position);
    }

    [Fact]
    public async Task ReadLineKeepsIncompleteBytesAlreadyHeldByTheDecoder()
    {
        var encoding = (System.Text.Encoding)System.Text.Encoding.UTF8.Clone();
        encoding.DecoderFallback = new System.Text.DecoderReplacementFallback("\n");
        using var source = new MemoryStream([0xc2, 0xc3, 0xa9, (byte)'\n']);
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        Assert.Empty(await reader.ReadAsync(encoding, "\n", token));
        Assert.Equal(2, source.Position);
        Assert.Equal("é", await reader.ReadAsync(encoding, "\n", token));
        Assert.Equal(4, source.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadLineClearsTheBufferedTailWhenResetOrTheFallbackChanges(bool changeFallback)
    {
        var encoding = (System.Text.Encoding)System.Text.Encoding.UTF8.Clone();
        encoding.DecoderFallback = new System.Text.DecoderReplacementFallback("甲\n残留");
        using var source = new MemoryStream([0xff, (byte)'B', (byte)'\n']);
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("甲", await reader.ReadAsync(encoding, "\n", token));
        if (changeFallback)
        {
            encoding.DecoderFallback = new System.Text.DecoderReplacementFallback("?");
        }
        else
        {
            reader.Reset();
        }

        Assert.Equal("B", await reader.ReadAsync(encoding, "\n", token));
    }

    [Fact]
    public async Task ReadLineResumesAfterRepeatedTimeoutsWithinAMultibyteCharacter()
    {
        var encoding = System.Text.Encoding.UTF8;
        using var source = new MemoryStream(encoding.GetBytes("甲😀乙\n下一行\n"));
        var timeoutPosition = encoding.GetByteCount("甲") + 2;
        var timeout = new TimeoutException("Simulated serial read timeout.");
        var allowRemainingBytes = false;
        var reader = new SerialLineReader(_ => !allowRemainingBytes && source.Position == timeoutPosition
            ? ValueTask.FromException<int>(timeout)
            : ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Same(timeout, await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync(encoding, "\n", token)));
            Assert.Equal(timeoutPosition, source.Position);
        }

        allowRemainingBytes = true;
        Assert.Equal("甲😀乙", await reader.ReadAsync(encoding, "\n", token));
        Assert.Equal("下一行", await reader.ReadAsync(encoding, "\n", token));
    }

    [Fact]
    public async Task ReadLineResumesASeparatorInterruptedByCancellation()
    {
        var encoding = System.Text.Encoding.UTF8;
        using var source = new MemoryStream(encoding.GetBytes("前缀aab后缀aab"));
        var pausePosition = encoding.GetByteCount("前缀aa");
        var token = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var waitingForBytes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new SerialLineReader(async readToken =>
        {
            if (source.Position == pausePosition && readToken == caller.Token)
            {
                waitingForBytes.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, readToken);
            }

            return source.ReadByte();
        });

        var first = reader.ReadAsync(encoding, "aab", caller.Token);
        try
        {
            await waitingForBytes.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            caller.Cancel();
        }

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(deadline.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(pausePosition, source.Position);
        Assert.Equal("前缀", await reader.ReadAsync(encoding, "aab", token));
        Assert.Equal("后缀", await reader.ReadAsync(encoding, "aab", token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadLineDropsAnInterruptedLineWhenResetOrTheDelimiterChanges(bool changeDelimiter)
    {
        var encoding = System.Text.Encoding.UTF8;
        var nextDelimiter = changeDelimiter ? "!" : "\r\n";
        using var source = new MemoryStream(encoding.GetBytes("old\rnew" + nextDelimiter));
        var allowRemainingBytes = false;
        var reader = new SerialLineReader(_ => !allowRemainingBytes && source.Position == 4
            ? ValueTask.FromException<int>(new TimeoutException("Simulated serial read timeout."))
            : ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync(encoding, "\r\n", token));

        if (!changeDelimiter)
        {
            reader.Reset();
        }

        allowRemainingBytes = true;
        Assert.Equal("new", await reader.ReadAsync(encoding, nextDelimiter, token));
    }

    [Fact]
    public async Task ReadLineUsesTheCurrentEncodingAndDelimiterOnEachCall()
    {
        var utf8 = System.Text.Encoding.UTF8;
        var utf32 = (System.Text.Encoding)System.Text.Encoding.UTF32.Clone();
        utf32.DecoderFallback = new System.Text.DecoderReplacementFallback("INVALID");
        using var source = new MemoryStream([
            .. utf8.GetBytes("甲xyz"),
            0xff, 0xff, 0xff, 0xff,
            .. utf32.GetBytes("aaab"),
            .. utf8.GetBytes("乙xyz")
        ]);
        var reader = new SerialLineReader(_ => ValueTask.FromResult(source.ReadByte()));
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("甲", await reader.ReadAsync(utf8, "xyz", token));
        Assert.Equal("INVALIDa", await reader.ReadAsync(utf32, "aab", token));
        Assert.Equal("乙", await reader.ReadAsync(utf8, "xyz", token));
        Assert.Equal(source.Length, source.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ByteOperationsValidateTheBufferBeforeAccessingThePort(bool write)
    {
        using var port = new SerialPort();
        var token = TestContext.Current.CancellationToken;
        Task Run(byte[] buffer, int offset, int count) => write
            ? port.WriteAsync(buffer, offset, count, token)
            : port.ReadAsync(buffer, offset, count, token);

        await Assert.ThrowsAsync<ArgumentNullException>("buffer", () => Run(null!, 0, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("offset", () => Run(new byte[1], -1, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("count", () => Run(new byte[1], 0, -1));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new byte[1], 1, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new byte[1], int.MaxValue, int.MaxValue));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new byte[1], 2, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyByteOperationsCompleteWithoutAccessingThePort(bool write)
    {
        using var port = new SerialPort();
        var token = TestContext.Current.CancellationToken;
        var buffer = new byte[1];

        if (write)
        {
            var operation = port.WriteAsync(buffer, buffer.Length, 0, token);
            Assert.True(operation.IsCompletedSuccessfully);
            await operation;
        }
        else
        {
            var operation = port.ReadAsync(buffer, buffer.Length, 0, token);
            Assert.True(operation.IsCompletedSuccessfully);
            Assert.Equal(0, await operation);
        }

        var canceled = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write
            ? port.WriteAsync(buffer, buffer.Length, 0, canceled)
            : port.ReadAsync(buffer, buffer.Length, 0, canceled));
        Assert.Equal(canceled, error.CancellationToken);
    }

    [Theory]
    [InlineData(false, 40)]
    [InlineData(false, 0)]
    [InlineData(true, 40)]
    public async Task UpdatedTimeoutAppliesToTheNextAsyncOperation(bool write, int timeout)
    {
        using var port = new SerialPort(new SerialPortOptions
        {
            PortName = "COM1",
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = SerialPort.InfiniteTimeout
        });
        ISerialPort connection = port;
        var buffer = new byte[1];
        Task StartOperation(CancellationToken token) => write
            ? connection.WriteAsync(buffer, 0, buffer.Length, token)
            : connection.ReadAsync(buffer, 0, buffer.Length, token);

        await WhileClosingAsync(port, async token =>
        {
            using var originalCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var original = StartOperation(originalCancellation.Token);
            try
            {
                if (write)
                {
                    connection.WriteTimeout = timeout;
                }
                else
                {
                    connection.ReadTimeout = timeout;
                }

                using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
                guard.CancelAfter(TimeSpan.FromSeconds(2));
                var updated = StartOperation(guard.Token);

                var timeoutError = await Assert.ThrowsAsync<TimeoutException>(() => updated.WaitAsync(token));
                Assert.IsAssignableFrom<OperationCanceledException>(timeoutError.InnerException);
                Assert.False(original.IsCompleted);
            }
            finally
            {
                originalCancellation.Cancel();
                var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.WaitAsync(token));
                Assert.Equal(originalCancellation.Token, cancellation.CancellationToken);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InfiniteTimeoutDisablesTheConfiguredAsyncDeadline(bool write)
    {
        using var port = new SerialPort(new SerialPortOptions { PortName = "COM1", ReadTimeout = 40, WriteTimeout = 40 });

        await WhileClosingAsync(port, async token =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task operation;
            if (write)
            {
                port.WriteTimeout = SerialPort.InfiniteTimeout;
                operation = port.WriteLineAsync("test", cancellation.Token);
            }
            else
            {
                port.ReadTimeout = SerialPort.InfiniteTimeout;
                operation = port.ReadLineAsync(cancellation.Token);
            }

            var observation = Task.Delay(TimeSpan.FromMilliseconds(200), token);
            var completed = await Task.WhenAny(operation, observation);
            cancellation.Cancel();

            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.Same(observation, completed);
        });
    }

    [Fact]
    public async Task WriteLineEncodesACharacterSplitBetweenTextAndNewLine()
    {
        using var port = new SerialPort
        {
            Encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            NewLine = "\uDE00\n"
        };

        // A closed port lets the test distinguish successful encoding from an encoding error without hardware.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            port.WriteLineAsync("\uD83D", TestContext.Current.CancellationToken));
        Assert.Equal("Serial port is not open.", error.Message);
    }

    [Fact]
    public async Task WriteLineHonorsPreCancellationBeforeEncoding()
    {
        using var port = new SerialPort
        {
            Encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
        };
        var canceled = new CancellationToken(canceled: true);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            port.WriteLineAsync("\uD83D", canceled));
        Assert.Equal(canceled, error.CancellationToken);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(15, true)]
    [InlineData(1024, true)]
    public void EncodeLineMatchesTheBytesOfTheCompleteString(int prefixLength, bool splitSurrogatePair)
    {
        var encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var prefix = new string('甲', prefixLength);
        var text = splitSurrogatePair ? prefix + '\uD83D' : prefix;
        var newLine = splitSurrogatePair ? "\uDE00\r\n" : "\r\n";
        var expected = encoding.GetBytes(text + newLine);
        var bytes = new byte[encoding.GetMaxByteCount(text.Length + newLine.Length)];

        var length = SerialPort.EncodeLine(encoding, text, newLine, bytes);

        Assert.Equal(expected, bytes.AsSpan(0, length).ToArray());
    }

    private sealed class IdleSerialPort(CancellationToken stopWaiting = default) : SerialPort(new SerialPortOptions
    {
        PortName = "COM1",
        ReadTimeout = InfiniteTimeout
    })
    {
        public TaskCompletionSource WaitingForInput { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override int GetAvailableBytes()
        {
            stopWaiting.ThrowIfCancellationRequested();
            WaitingForInput.TrySetResult();
            return 0;
        }
    }

    private sealed class PausedWriteSerialPort() : SerialPort(new SerialPortOptions
    {
        PortName = "COM1",
        WriteTimeout = InfiniteTimeout
    })
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteFirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int WritesStarted { get; private set; }

        internal override Task WriteToPortAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (++WritesStarted != 1)
            {
                return Task.CompletedTask;
            }

            WriteStarted.SetResult();
            return CompleteFirstWrite.Task;
        }
    }

    private static async Task WhileClosingAsync(SerialPort port, Func<CancellationToken, Task> check)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var finishClosing = new ManualResetEventSlim();
        var closingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) =>
        {
            closingStarted.TrySetResult();
            finishClosing.Wait(deadline.Token);
        };
        port.Disposed += handler;
        var closing = Task.Run(port.Close, deadline.Token);

        try
        {
            await closingStarted.Task.WaitAsync(deadline.Token);
            await check(deadline.Token);
        }
        finally
        {
            finishClosing.Set();
            try
            {
                await closing.WaitAsync(deadline.Token);
            }
            finally
            {
                port.Disposed -= handler;
            }
        }
    }

    [Fact]
    [Trait("Category", "Hardware")]
    public async Task Test_ReadAsync_Timeout()
    {
        var port = new SerialPort("Com5", 115200);
        port.Open();
        var buffer = new byte[102];
        port.ReadTimeout = (int)TimeSpan.FromSeconds(5).TotalMilliseconds;
        await Assert.ThrowsAsync<TimeoutException>(
            () => port.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None));
    }
}
