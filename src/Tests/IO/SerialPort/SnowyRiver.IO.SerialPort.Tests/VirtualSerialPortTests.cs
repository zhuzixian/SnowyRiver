using System.Diagnostics;
using System.Text;
using NativeSerialPort = System.IO.Ports.SerialPort;

namespace SnowyRiver.IO.SerialPort.Tests;

public class VirtualSerialPortTests
{
    [Fact]
    [Trait("Category", "Hardware")]
    public async Task ReadExistingPreservesAllBytesAfterStrictUtf8DecodingFails()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var peer = new NativeSerialPort("COM4", 115200) { WriteTimeout = 1000 };
        using var port = new SerialPort("COM3", 115200)
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            ReadTimeout = 1000
        };
        peer.Open();
        port.Open();

        byte[] input = [(byte)'A', 0xff, (byte)'B'];
        peer.Write(input, 0, input.Length);
        while (port.BytesToRead < input.Length) await Task.Delay(1, token);
        Assert.Throws<DecoderFallbackException>(() => port.ReadExisting());

        var received = new byte[input.Length];
        var offset = 0;
        while (offset < received.Length)
            offset += await port.ReadAsync(received, offset, received.Length - offset, token);
        Assert.Equal(input, received);
        Assert.Equal(0, port.BytesToRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Hardware")]
    public async Task ReadExistingResumesTimedOutLineIncludingASplitUtf8Character(bool useAsync)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var peer = new NativeSerialPort("COM4", 115200) { Encoding = Encoding.UTF8, WriteTimeout = 1000 };
        using var port = new SerialPort("COM3", 115200) { Encoding = Encoding.UTF8, ReadTimeout = 150, NewLine = "\n" };
        peer.Open();
        port.Open();

        var prefix = Encoding.UTF8.GetBytes("前缀😀");
        var split = prefix.Length - 2;
        peer.Write(prefix, 0, split);
        while (port.BytesToRead < split) await Task.Delay(1, token);
        if (useAsync) await Assert.ThrowsAsync<TimeoutException>(() => port.ReadLineAsync(token));
        else Assert.Throws<TimeoutException>(() => port.ReadLine());

        Assert.Equal("前缀", port.ReadExisting());
        Assert.Equal(2, port.BytesToRead);

        peer.Write(prefix, split, prefix.Length - split);
        peer.Write("尾");
        while (port.BytesToRead < 2 + 2 + Encoding.UTF8.GetByteCount("尾")) await Task.Delay(1, token);
        Assert.Equal("😀尾", port.ReadExisting());
        Assert.Empty(port.ReadExisting());

        await SendPartialLine(port, peer, "原始", token);
        if (useAsync) await Assert.ThrowsAsync<TimeoutException>(() => port.ReadLineAsync(token));
        else Assert.Throws<TimeoutException>(() => port.ReadLine());
        var originalBytes = Encoding.UTF8.GetBytes("原始");
        var bytes = new byte[originalBytes.Length];
        Assert.Equal(bytes.Length, useAsync
            ? await port.ReadAsync(bytes, 0, bytes.Length, token)
            : port.Read(bytes, 0, bytes.Length));
        Assert.Equal(originalBytes, bytes);
        Assert.Empty(port.ReadExisting());
    }

    [Fact]
    [Trait("Category", "Hardware")]
    public async Task Com3ClosesWhileDiscardingAnOversizedLineAndCanReopen()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var peer = new NativeSerialPort("COM4", 115200)
        {
            NewLine = "\r\n", ReadTimeout = 1000, WriteTimeout = 1000,
        };
        using var port = new SerialPort("COM3", 115200)
        {
            NewLine = peer.NewLine, WriteTimeout = 1000, MaxLineLength = 8,
        };
        peer.Open();
        port.Open();

        for (var round = 0; round < 12; round++)
        {
            port.ReadTimeout = NativeSerialPort.InfiniteTimeout;
            var synchronous = round % 2 == 0;
            await SendPartialLine(port, peer, "012345678", token);
            if (synchronous)
                Assert.Throws<InvalidDataException>(() => port.ReadLine());
            else
                await Assert.ThrowsAsync<InvalidDataException>(() => port.ReadLineAsync(token));

            // Leave the old connection halfway through the oversized frame's delimiter.
            await SendPartialLine(port, peer, "tail\r", token);
            Task<string>? queued = null;
            Func<Task> read = synchronous
                ? () => Task.FromResult(port.ReadLine())
                : () => port.ReadLineAsync(token);
            await CloseWhileBlocked(port, synchronous ? "Discard/ReadLine" : "Discard/ReadLineAsync", read, async pending =>
            {
                while (port.BytesToRead != 0 && !pending.IsCompleted)
                    await Task.Delay(1, token);
                queued = port.ReadLineAsync(token);
                Assert.False(queued.IsCompleted);
            }, () => peer.Write("\ncleanup\r\nqueued\r\n"), token);

            port.Open();
            port.ReadTimeout = 1000;
            peer.WriteLine($"rx{round}");
            var signalled = await Assert.ThrowsAsync<InvalidOperationException>(() => queued!.WaitAsync(token));
            Assert.Equal("The serial port is closing.", signalled.Message);
            Assert.Equal($"rx{round}", await port.ReadLineAsync(token));
            port.WriteLine($"tx{round}");
            Assert.Equal($"tx{round}", peer.ReadLine());
        }
    }

    [Fact]
    [Trait("Category", "Hardware")]
    public async Task Com3ClosesDuringIoAndCanReopen()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        using var peer = new NativeSerialPort("COM4", 115200)
        {
            Encoding = Encoding.UTF8,
            NewLine = "\r\n",
            ReadTimeout = 1000,
            WriteTimeout = 1000
        };
        using var port = new SerialPort("COM3", 115200)
        {
            Encoding = peer.Encoding,
            NewLine = peer.NewLine,
            WriteTimeout = 1000
        };
        peer.Open();
        port.Open();

        for (var cycle = 0; cycle < 3; cycle++)
        {
            await VerifyCloseAndReopen(port, peer, NativeSerialPort.InfiniteTimeout, token);
            await VerifyCloseAndReopen(port, peer, 30_000, token);
        }

        port.ReadTimeout = 0;
        await SendPartialLine(port, peer, "超时前", token);
        Assert.Throws<TimeoutException>(() => port.ReadLine());
        Assert.Equal(port.Encoding.GetByteCount("超时前"), port.BytesToRead);

        port.ReadTimeout = 1000;
        peer.WriteLine("接着读");
        Assert.Equal("超时前接着读", port.ReadLine());

        await VerifyOtherReads(port, peer, token);
        await VerifyFlowControlledWrites(port, peer, token);

        port.WriteLine("关闭前已发送");
        port.Close();
        Assert.Equal("关闭前已发送", peer.ReadLine());
        ReopenAndVerifyBidirectional(port, peer);

        await VerifyAsyncReads(port, peer, token);
        await VerifyAsyncWrites(port, peer, token);
        await VerifyAsyncWriteCancellation(port, peer, token);
        await VerifyQueuedIoAcrossReopens(port, peer, token);
        await VerifyEncodingInterruptedByReopen(port, peer, token);

        var priorReadTimeout = port.ReadTimeout;
        var priorMaxLineLength = port.MaxLineLength;
        port.ReadTimeout = 1000;
        port.MaxLineLength = 4;
        try
        {
            peer.Write("123456\r\n正常\r\n");
            await Assert.ThrowsAsync<InvalidDataException>(() => port.ReadLineAsync(token));
            Assert.Equal("正常", port.ReadLine());

            peer.Write("123456\r\nABCD\r\n");
            Assert.Throws<InvalidDataException>(() => port.ReadLine());
            Assert.Equal("ABCD", await port.ReadLineAsync(token));
        }
        finally
        {
            port.MaxLineLength = priorMaxLineLength;
            port.ReadTimeout = priorReadTimeout;
        }
    }

    private static async Task VerifyCloseAndReopen(SerialPort port, NativeSerialPort peer, int readTimeout,
        CancellationToken token)
    {
        port.ReadTimeout = readTimeout;
        await SendPartialLine(port, peer, "关闭前半行", token);

        await CloseWhileBlocked(port, nameof(port.ReadLine), () => port.ReadLine(), async read =>
        {
            while (port.BytesToRead > 0 && !read.IsCompleted)
            {
                await Task.Delay(1, token);
            }
        }, () => peer.Write(peer.NewLine), token);
        Assert.Equal(readTimeout, port.ReadTimeout);
        ReopenAndVerifyBidirectional(port, peer);

        peer.Write("指定分隔符<END>");
        Assert.Equal("指定分隔符", port.ReadTo("<END>"));
    }

    private static async Task VerifyOtherReads(SerialPort port, NativeSerialPort peer, CancellationToken token)
    {
        Assert.Empty(port.ReadExisting());
        var bytes = new byte[32];
        var chars = new char[32];
        var reads = new (string Name, Action Run, bool PartialCharacter)[]
        {
            ("Read(byte[])", () => port.Read(bytes, 0, bytes.Length), false),
            (nameof(port.ReadByte), () => port.ReadByte(), false),
            ("Read(char[])", () => port.Read(chars, 0, chars.Length), true),
            (nameof(port.ReadChar), () => port.ReadChar(), true)
        };
        foreach (var read in reads)
        {
            port.ReadTimeout = NativeSerialPort.InfiniteTimeout;
            if (read.PartialCharacter)
                peer.Write([0xE4], 0, 1); // First byte of the UTF-8 encoding of 中.

            await CloseWhileBlocked(port, read.Name, read.Run, _ => Task.Delay(75, token), () =>
            {
                if (read.PartialCharacter)
                    peer.Write([0xB8, 0xAD], 0, 2);
                else
                    peer.Write("A");
            }, token);
            Assert.Equal(NativeSerialPort.InfiniteTimeout, port.ReadTimeout);
            ReopenAndVerifyBidirectional(port, peer);
        }

        port.ReadTimeout = 80;
        Assert.Throws<TimeoutException>(() => port.ReadByte());
        Assert.Equal(80, port.ReadTimeout);

        port.ReadTimeout = 1000;
        peer.Write([0xE4], 0, 1);
        while (port.BytesToRead == 0)
        {
            await Task.Delay(1, token);
        }
        Assert.Empty(port.ReadExisting());
        var character = Task.Run(port.ReadChar, token);
        await Task.Delay(75, token);
        Assert.False(character.IsCompleted);
        peer.Write([0xB8, 0xAD], 0, 2);
        Assert.Equal((int)'中', await character.WaitAsync(token));
    }

    private static async Task VerifyFlowControlledWrites(SerialPort port, NativeSerialPort peer, CancellationToken token)
    {
        port.Handshake = System.IO.Ports.Handshake.RequestToSend;
        var payload = new string('W', 8192);
        var bytes = Encoding.ASCII.GetBytes(payload);
        var chars = payload.ToCharArray();
        var writes = new (string Name, Action Run)[]
        {
            ("Write(byte[])", () => port.Write(bytes, 0, bytes.Length)),
            ("Write(string)", () => port.Write(payload)),
            ("Write(char[])", () => port.Write(chars, 0, chars.Length)),
            (nameof(port.WriteLine), () => port.WriteLine(payload))
        };

        foreach (var write in writes)
        {
            port.WriteTimeout = NativeSerialPort.InfiniteTimeout;
            await PauseTransmission(port, peer, token);
            await CloseWhileBlocked(port, write.Name, write.Run,
                pending => WaitForPendingWrite(port, pending, token), () => peer.RtsEnable = true, token);
            Assert.Equal(NativeSerialPort.InfiniteTimeout, port.WriteTimeout);
            Assert.Equal(0, peer.BytesToRead);

            peer.RtsEnable = true;
            ReopenAndVerifyBidirectional(port, peer);
        }
    }

    private static async Task VerifyAsyncReads(SerialPort port, NativeSerialPort peer, CancellationToken token)
    {
        port.ReadTimeout = NativeSerialPort.InfiniteTimeout;
        await CloseWhileBlocked(port, nameof(port.ReadAsync), () => port.ReadAsync(new byte[16], 0, 16, token),
            _ => Task.Delay(50, token), () => peer.Write("A"), token);
        port.Open();
        await VerifyAsyncBidirectional(port, peer, token);

        port.ReadTimeout = NativeSerialPort.InfiniteTimeout;
        await SendPartialLine(port, peer, "异步关闭前半行", token);
        await CloseWhileBlocked(port, nameof(port.ReadLineAsync), () => port.ReadLineAsync(token), async pending =>
        {
            while (port.BytesToRead > 0 && !pending.IsCompleted)
            {
                await Task.Delay(1, token);
            }
        }, () => peer.Write(peer.NewLine), token);
        port.Open();
        await VerifyAsyncBidirectional(port, peer, token);
    }

    private static async Task VerifyAsyncWrites(SerialPort port, NativeSerialPort peer, CancellationToken token)
    {
        var payload = new string('W', 8192);
        var bytes = Encoding.ASCII.GetBytes(payload);
        var writes = new (string Name, Func<Task> Run, int Timeout)[]
        {
            (nameof(port.WriteAsync), () => port.WriteAsync(bytes, 0, bytes.Length, token), NativeSerialPort.InfiniteTimeout),
            (nameof(port.WriteLineAsync), () => port.WriteLineAsync(payload, token), 30_000)
        };

        foreach (var write in writes)
        {
            port.ReadTimeout = NativeSerialPort.InfiniteTimeout;
            port.WriteTimeout = write.Timeout;
            await PauseTransmission(port, peer, token);

            Task[] queued = [];
            await CloseWhileBlocked(port, write.Name, write.Run, async pending =>
            {
                await WaitForPendingWrite(port, pending, token);
                queued = [port.ReadAsync(new byte[16], 0, 16, token), port.WriteLineAsync("关闭前排队", token)];
                Assert.All(queued, static operation => Assert.False(operation.IsCompleted));
            }, () => peer.RtsEnable = true, token);

            foreach (var operation in queued)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => operation.WaitAsync(token));
            }
            Assert.Equal(write.Timeout, port.WriteTimeout);
            Assert.Equal(0, peer.BytesToRead);

            peer.RtsEnable = true;
            port.Open();
            await VerifyAsyncBidirectional(port, peer, token);
        }
    }

    private static async Task VerifyAsyncWriteCancellation(SerialPort port, NativeSerialPort peer, CancellationToken token)
    {
        var bytes = new byte[8192];
        foreach (var cancelByCaller in new[] { true, false })
        {
            port.WriteTimeout = cancelByCaller ? NativeSerialPort.InfiniteTimeout : 200;
            await PauseTransmission(port, peer, token);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var elapsed = Stopwatch.StartNew();
            var pending = port.WriteAsync(bytes, 0, bytes.Length, caller.Token);
            try
            {
                await WaitForPendingWrite(port, pending, token);
                Assert.False(pending.IsCompleted);
                if (cancelByCaller)
                {
                    elapsed.Restart();
                    caller.Cancel();
                    var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => pending.WaitAsync(TimeSpan.FromSeconds(1), token));
                    Assert.Equal(caller.Token, error.CancellationToken);
                }
                else
                {
                    var error = await Assert.ThrowsAsync<TimeoutException>(
                        () => pending.WaitAsync(TimeSpan.FromSeconds(1), token));
                    Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
                }

                Assert.True(port.IsOpen);
                Assert.Equal(0, port.BytesToWrite);
                Assert.Equal(0, peer.BytesToRead);
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"{(cancelByCaller ? "Caller cancellation" : "WriteTimeout")}: Ended={elapsed.Elapsed.TotalMilliseconds:F1} ms");
            }
            finally
            {
                peer.RtsEnable = true;
                await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(2), token));
            }

            await VerifyAsyncBidirectional(port, peer, token);
        }
    }

    private static async Task VerifyAsyncBidirectional(SerialPort port, NativeSerialPort peer, CancellationToken token)
    {
        port.ReadTimeout = 1000;
        port.WriteTimeout = 1000;

        peer.WriteLine("异步接收😀");
        Assert.Equal("异步接收😀", await port.ReadLineAsync(token));
        var response = Encoding.UTF8.GetBytes("异步");
        await port.WriteAsync(response, 0, response.Length, token);
        await port.WriteLineAsync("发送😀", token);
        Assert.Equal("异步发送😀", peer.ReadLine());

        peer.Write("A");
        var received = new byte[1];
        Assert.Equal(1, await port.ReadAsync(received, 0, received.Length, token));
        Assert.Equal((byte)'A', received[0]);
    }

    private static async Task VerifyQueuedIoAcrossReopens(SerialPort port, NativeSerialPort peer, CancellationToken token)
    {
        const int rounds = 100;
        var blockingPayload = new byte[8192];
        var maxReopenMs = 0d;
        var rejected = 0;
        var concurrentCloses = 0;

        for (var round = 1; round <= rounds; round++)
        {
            port.ReadTimeout = NativeSerialPort.InfiniteTimeout;
            port.WriteTimeout = NativeSerialPort.InfiniteTimeout;
            var pending = new Task[9];
            try
            {
                if (round % 2 == 0)
                {
                    await PauseTransmission(port, peer, token);
                    pending[0] = port.WriteAsync(blockingPayload, 0, blockingPayload.Length, token);
                    await WaitForPendingWrite(port, pending[0], token);
                }
                else
                {
                    await SendPartialLine(port, peer, $"旧半行-{round}", token);
                    pending[0] = port.ReadLineAsync(token);
                    while (port.BytesToRead > 0 && !pending[0].IsCompleted)
                    {
                        await Task.Delay(1, token);
                    }
                }

                for (var index = 1; index < pending.Length; index += 4)
                {
                    var raw = Encoding.UTF8.GetBytes($"旧字节-{round}-{index}{port.NewLine}");
                    pending[index] = port.ReadAsync(new byte[16], 0, 16, token);
                    pending[index + 1] = port.WriteLineAsync($"旧行-{round}-{index}", token);
                    pending[index + 2] = port.ReadLineAsync(token);
                    pending[index + 3] = port.WriteAsync(raw, 0, raw.Length, token);
                }
                Assert.All(pending, static operation => Assert.False(operation.IsCompleted));

                var elapsed = Stopwatch.StartNew();
                if (round % 10 == 0)
                {
                    await Task.WhenAll(Task.Run(port.Close, token), Task.Run(port.Close, token))
                        .WaitAsync(TimeSpan.FromSeconds(2), token);
                    port.Open();
                    concurrentCloses++;
                }
                else
                {
                    await Task.Run(() =>
                    {
                        port.Close();
                        port.Open();
                    }, token).WaitAsync(TimeSpan.FromSeconds(2), token);
                }
                maxReopenMs = Math.Max(maxReopenMs, elapsed.Elapsed.TotalMilliseconds);
            }
            finally
            {
                peer.RtsEnable = true;
            }

            // Exercise the new connection before waiting for any old operation to finish.
            await VerifyTrafficAfterReopen(port, peer, round.ToString(), token);
            foreach (var operation in pending)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => operation.WaitAsync(TimeSpan.FromSeconds(2), token));
                rejected++;
            }
            Assert.Equal(0, peer.BytesToRead);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Stress: rounds={rounds}, rejected old I/O={rejected}, concurrent closes={concurrentCloses}, max close/reopen={maxReopenMs:F1} ms");
    }

    private static async Task VerifyEncodingInterruptedByReopen(SerialPort port, NativeSerialPort peer,
        CancellationToken token)
    {
        const string staleLine = "重开前开始编码的旧行";
        using var encoding = new PausedEncoding(staleLine.Length + port.NewLine.Length, token);
        port.Encoding = encoding;
        var staleWrite = Task.Run(() => port.WriteLineAsync(staleLine, token), token);
        try
        {
            await encoding.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
            await Task.Run(() =>
            {
                port.Close();
                port.Open();
            }, token).WaitAsync(TimeSpan.FromSeconds(2), token);
        }
        finally
        {
            encoding.Resume.Set();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => staleWrite.WaitAsync(TimeSpan.FromSeconds(2), token));
        port.Encoding = peer.Encoding;
        await VerifyTrafficAfterReopen(port, peer, "编码中断", token);
        Assert.Equal(0, peer.BytesToRead);
        TestContext.Current.TestOutputHelper?.WriteLine("A write paused in encoding was rejected after reopen.");
    }

    private static async Task VerifyTrafficAfterReopen(SerialPort port, NativeSerialPort peer, string round,
        CancellationToken token)
    {
        port.ReadTimeout = 1000;
        port.WriteTimeout = 1000;
        var incoming = $"新接收-{round}-😀";
        var outgoing = $"新发送-{round}-😀";

        peer.WriteLine(incoming);
        var read = port.ReadLineAsync(token);
        await port.WriteLineAsync(outgoing, token).WaitAsync(TimeSpan.FromSeconds(2), token);
        Assert.Equal(incoming, await read.WaitAsync(TimeSpan.FromSeconds(2), token));
        Assert.Equal(outgoing, peer.ReadLine());
    }

    private sealed class PausedEncoding(int pausedCharCount, CancellationToken token) : UTF8Encoding, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Resume { get; } = new();

        public override int GetMaxByteCount(int charCount)
        {
            if (charCount == pausedCharCount)
            {
                Entered.TrySetResult();
                Resume.Wait(token);
            }

            return base.GetMaxByteCount(charCount);
        }

        public void Dispose() => Resume.Dispose();
    }

    private static async Task PauseTransmission(SerialPort port, NativeSerialPort peer, CancellationToken token)
    {
        peer.RtsEnable = false;
        while (port.CtsHolding)
        {
            await Task.Delay(1, token);
        }
    }

    private static async Task WaitForPendingWrite(SerialPort port, Task pending, CancellationToken token)
    {
        while (port.BytesToWrite == 0 && !pending.IsCompleted)
        {
            await Task.Delay(1, token);
        }
    }

    private static Task CloseWhileBlocked(SerialPort port, string operationName, Action operation,
        Func<Task, Task> waitUntilBlocked, Action releaseForCleanup, CancellationToken token)
        => CloseWhileBlocked(port, operationName, () =>
        {
            operation();
            return Task.CompletedTask;
        }, waitUntilBlocked, releaseForCleanup, token);

    private static async Task CloseWhileBlocked(SerialPort port, string operationName, Func<Task> operation,
        Func<Task, Task> waitUntilBlocked, Action releaseForCleanup, CancellationToken token)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Task.Run(async () =>
        {
            started.SetResult();
            await operation();
        }, token);
        try
        {
            await started.Task.WaitAsync(token);
            await waitUntilBlocked(pending);
            Assert.False(pending.IsCompleted);
            var closeElapsed = Stopwatch.StartNew();
            await Task.Run(port.Close, token).WaitAsync(TimeSpan.FromSeconds(1), token);
            closeElapsed.Stop();
            TestContext.Current.TestOutputHelper?.WriteLine($"{operationName}: Close={closeElapsed.Elapsed.TotalMilliseconds:F1} ms");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(token));
            Assert.Equal("The serial port is closing.", error.Message);
            Assert.False(port.IsOpen);
        }
        finally
        {
            if (!pending.IsCompleted && port.IsOpen)
            {
                releaseForCleanup();
                await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(2), token));
            }
        }
    }

    private static void ReopenAndVerifyBidirectional(SerialPort port, NativeSerialPort peer)
    {
        var reopenElapsed = Stopwatch.StartNew();
        port.Open();
        TestContext.Current.TestOutputHelper?.WriteLine($"Reopen={reopenElapsed.Elapsed.TotalMilliseconds:F1} ms");
        Assert.True(port.IsOpen);
        port.ReadTimeout = 1000;
        port.WriteTimeout = 1000;

        peer.WriteLine("重开后接收😀");
        Assert.Equal("重开后接收😀", port.ReadLine());
        port.Write([0, (byte)'A', 0], 1, 1);
        port.Write("乙");
        port.Write(['_', '丙', '_'], 1, 1);
        port.WriteLine("😀");
        Assert.Equal("A乙丙😀", peer.ReadLine());
    }

    private static async Task SendPartialLine(SerialPort port, NativeSerialPort peer, string text,
        CancellationToken token)
    {
        var byteCount = peer.Encoding.GetByteCount(text);
        peer.Write(text);
        while (port.BytesToRead < byteCount)
        {
            await Task.Delay(1, token);
        }
    }
}
