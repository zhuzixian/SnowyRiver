using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Ports;
using FluentModbus;
using Polly;
using SnowyRiver.Modbus.FluentModbus;
using ModbusRtuSerialPort = SnowyRiver.Modbus.FluentModbus.ModbusRtuSerialPort;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public class RetryModbusRtuClientTests
{
    [Fact]
    public async Task SerialRtuWriteCancellationAfterDispatchReportsAnUnknownOutcome()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var transport = new ModbusRtuClient();
        var port = new WithheldRtuReplyPort();
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        client.Initialize(port, ModbusEndianness.LittleEndian);
        try
        {
            var write = client.WriteSingleRegisterAsync(1, 12, (ushort)42, cancellation.Token);
            await port.Dispatched.Task.WaitAsync(deadline.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => write.WaitAsync(deadline.Token));
        }
        finally
        {
            await cancellation.CancelAsync();
            client.Close();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsyncPassesOperationTimeoutToCallback(bool returnsResult)
    {
        using var transport = new ModbusRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions { Timeout = TimeSpan.FromMilliseconds(50) },
            Policy.Handle<Exception>().RetryAsync(0),
            transport);
        using var testDeadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testDeadline.CancelAfter(TimeSpan.FromSeconds(2));

        if (returnsResult)
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                client.ExecuteAsync(async (_, token) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return 1;
                }, cancellationToken: testDeadline.Token));
        }
        else
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                client.ExecuteAsync(
                    (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
                    cancellationToken: testDeadline.Token));
        }
    }

    [Fact]
    public async Task ExecuteAsyncPreservesCancellationThatIsNotAnOperationTimeout()
    {
        using var transport = new ModbusRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions { Timeout = TimeSpan.FromMinutes(1) },
            Policy.Handle<Exception>().RetryAsync(0),
            transport);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ExecuteAsync(
                (_, _) => Task.FromCanceled(new CancellationToken(canceled: true)),
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsyncPassesThroughTheCallerTokenWhenThereIsNoOperationTimeout(bool hasCallerToken)
    {
        using var transport = new ModbusRtuClient();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var callerToken = hasCallerToken ? caller.Token : CancellationToken.None;
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);

        var operationToken = await client.ExecuteAsync((_, token) => Task.FromResult(token),
            cancellationToken: callerToken);

        Assert.Equal(callerToken, operationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationStopsAnActiveOperationWithoutRetrying(bool hasOperationTimeout)
    {
        using var transport = new ModbusRtuClient();
        using var caller = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var retries = 0;
        var policy = Policy.Handle<TimeoutException>().RetryAsync(1, (_, _) => retries++);
        var options = new ModbusRtuClientOptions
        {
            Timeout = hasOperationTimeout ? TimeSpan.FromMinutes(1) : Timeout.InfiniteTimeSpan
        };
        var client = new RetryModbusRtuClient(options, policy, transport) { CallbackRetryPolicy = policy };

        var operation = client.ExecuteAsync(async token =>
        {
            var delay = Task.Delay(Timeout.InfiniteTimeSpan, token);
            caller.Cancel();
            await delay;
        }, cancellationToken: caller.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(deadline.Token));
        Assert.True(operation.IsCanceled);
        Assert.Equal(0, retries);
    }

    [Fact]
    public async Task RetriedOperationGetsAFreshTimeout()
    {
        using var transport = new ModbusRtuClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var policy = Policy.Handle<TimeoutException>().RetryAsync(1);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions { Timeout = TimeSpan.FromMilliseconds(100) }, policy, transport)
        {
            CallbackRetryPolicy = policy
        };
        var attempts = 0;

        var result = await client.ExecuteAsync(async (_, token) =>
        {
            if (++attempts == 1)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            token.ThrowIfCancellationRequested();
            return 42;
        }, cancellationToken: deadline.Token);

        Assert.Equal(42, result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task WriteOperationsRespectTheMinimumAccessInterval()
    {
        using var transport = new CountingRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<Exception>().RetryAsync(0), transport)
        {
            MinAccessIntervalTime = TimeSpan.FromMinutes(1)
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await client.WriteSingleCoilAsync(1, 0, true, cancellation.Token);
        var secondWrite = client.WriteSingleCoilAsync(1, 0, false, cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondWrite);
        Assert.Equal(1, transport.RequestCount);
    }

    [Fact]
    public async Task PendingWriteResumesAfterTheMinimumAccessIntervalElapses()
    {
        using var transport = new CountingRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport)
        {
            MinAccessIntervalTime = TimeSpan.FromMilliseconds(25)
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));

        var firstWriteStarted = Stopwatch.GetTimestamp();
        await client.WriteSingleCoilAsync(1, 0, true, deadline.Token);
        await client.WriteSingleCoilAsync(1, 0, false, deadline.Token);

        Assert.True(Stopwatch.GetElapsedTime(firstWriteStarted) >= client.MinAccessIntervalTime);
        Assert.Equal(2, transport.RequestCount);
    }

    [Fact]
    public async Task FirstWriteDoesNotWaitForTheMinimumAccessInterval()
    {
        using var transport = new CountingRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport)
        {
            MinAccessIntervalTime = TimeSpan.MaxValue
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));

        await client.WriteSingleCoilAsync(1, 0, true, deadline.Token);

        Assert.Equal(1, transport.RequestCount);
        Assert.NotEqual(DateTime.MinValue, client.LastAccessTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingWriteUsesUpdatedAccessTiming(bool changeLastAccessTime)
    {
        using var transport = new CountingRtuClient();
        var client = new TimingRtuClient(transport)
        {
            MinAccessIntervalTime = TimeSpan.FromMinutes(1)
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));

        await client.WriteSingleCoilAsync(1, 0, true, deadline.Token);
        var pendingWrite = client.WriteSingleCoilAsync(1, 0, false, deadline.Token);
        Assert.False(pendingWrite.IsCompleted);

        if (changeLastAccessTime)
        {
            client.SetPreviousAccessTime(DateTime.Now.AddMinutes(-2));
        }
        else
        {
            client.MinAccessIntervalTime = TimeSpan.Zero;
        }

        await pendingWrite;
        Assert.Equal(2, transport.RequestCount);
    }

    [Fact]
    public async Task MinimumAccessIntervalBeyondTimerLimitRemainsCancelable()
    {
        using var transport = new CountingRtuClient();
        var client = new TimingRtuClient(transport)
        {
            MinAccessIntervalTime = TimeSpan.MaxValue
        };
        client.SetPreviousAccessTime(DateTime.Now.AddMinutes(1));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var pendingWrite = client.WriteSingleCoilAsync(1, 0, true, cancellation.Token);
        Assert.False(pendingWrite.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingWrite);
        Assert.Equal(0, transport.RequestCount);
    }

    [Fact]
    public async Task ReadCoilsAsyncKeepsPreviousResultsWhenTheTransportReusesItsBuffer()
    {
        using var transport = new ReusingCoilResponseRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        var cancellationToken = TestContext.Current.CancellationToken;

        var first = await client.ReadCoilsAsync(1, 0, 8, cancellationToken);
        var second = await client.ReadCoilsAsync(1, 0, 8, cancellationToken);

        Assert.Equal(new byte[] { 1 }, first.ToArray());
        Assert.Equal(new byte[] { 2 }, second.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackedBitReadsRejectUnexpectedResponseLength(bool readDiscreteInputs)
    {
        using var transport = new ReadResponseRtuClient(new byte[] { 0x01, 0x02 });
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidDataException>(() => readDiscreteInputs
            ? client.ReadDiscreteInputsAsync(1, 0, 8, token)
            : client.ReadCoilsAsync(1, 0, 8, token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2001)]
    [InlineData(2049)]
    public async Task PackedBitReadsRejectOutOfRangeQuantitiesBeforeSending(int quantity)
    {
        using var transport = new ReadResponseRtuClient(new byte[] { 0x01 });
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("quantity", () => client.ReadCoilsAsync(1, 0, quantity, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("quantity", () => client.ReadCoilsAsBoolArrayAsync(1, 0, quantity, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("quantity", () => client.ReadDiscreteInputsAsync(1, 0, quantity, token));
        Assert.Equal(0, transport.RequestCount);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65535)]
    [InlineData(65536)]
    public async Task ReadRequestsRejectInvalidAddressRangesBeforeSending(int startingAddress)
    {
        using var transport = new ReadResponseRtuClient(new byte[] { 0x01 });
        var retries = 0;
        var retryPolicy = Policy.Handle<ArgumentOutOfRangeException>().RetryAsync(1, (_, _) => retries++);
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), retryPolicy, transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.ReadCoilsAsync(1, startingAddress, 2, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.ReadCoilsAsBoolArrayAsync(1, startingAddress, 2, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.ReadDiscreteInputsAsync(1, startingAddress, 2, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.ReadHoldingRegistersAsync<ushort>(1, startingAddress, 2, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.ReadInputRegistersAsync<ushort>(1, startingAddress, 2, token));

        if (startingAddress == ushort.MaxValue)
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
                client.ReadHoldingRegistersAsync(1, ushort.MaxValue, 2, token));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
                client.ReadInputRegistersAsync(1, ushort.MaxValue, 2, token));
        }

        Assert.Equal(0, retries);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task ReadCoilsAsBoolArrayAsyncValidatesAddressesBeforeCallingAnOverride()
    {
        using var transport = new ModbusRtuClient();
        var client = new OverriddenCoilReadClient(transport, new byte[] { 0x03 });

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.ReadCoilsAsBoolArrayAsync(1, ushort.MaxValue, 2, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedRegisterReadsValidateAddressRangeUsingTheNumberOfRegisters(bool readInputRegisters)
    {
        const uint value = 0x12345678;
        using var transport = new ReadResponseRtuClient(BitConverter.GetBytes(value));
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;
        Task<uint[]> ReadAsync(int startingAddress) => readInputRegisters
            ? client.ReadInputRegistersAsync<uint>(1, startingAddress, 1, token)
            : client.ReadHoldingRegistersAsync<uint>(1, startingAddress, 1, token);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () => ReadAsync(ushort.MaxValue));
        Assert.Empty(transport.Requests);

        var values = await ReadAsync(ushort.MaxValue - 1);
        Assert.Equal(value, Assert.Single(values));
        var request = Assert.Single(transport.Requests);
        Assert.Equal((ushort)(ushort.MaxValue - 1), BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(1, 2)));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3, 2)));
    }

    [Fact]
    public async Task RawReadRequestsCanEndAtTheLastAddress()
    {
        const ushort bitAddress = ushort.MaxValue - 8;
        const ushort registerAddress = ushort.MaxValue - 1;
        byte[] bitData = [0x81, 0x01];
        byte[] registerData = [0x12, 0x34, 0x56, 0x78];
        using var transport = new ReadResponseRtuClient(bitData, bitData, registerData, registerData);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        Assert.Equal(bitData, (await client.ReadCoilsAsync(1, bitAddress, 9, token)).ToArray());
        Assert.Equal(bitData, await client.ReadDiscreteInputsAsync(1, bitAddress, 9, token));
        Assert.Equal(registerData, await client.ReadHoldingRegistersAsync(1, registerAddress, 2, token));
        Assert.Equal(registerData, await client.ReadInputRegistersAsync(1, registerAddress, 2, token));
        Assert.Equal(4, transport.RequestCount);
        Assert.All(transport.Requests.Take(2), frame =>
            Assert.Equal(bitAddress, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(1, 2))));
        Assert.All(transport.Requests.Skip(2), frame =>
            Assert.Equal(registerAddress, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(1, 2))));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ReadCoilsAsBoolArrayAsyncValidatesResponsesFromAnOverride(int responseLength)
    {
        using var transport = new ModbusRtuClient();
        var client = new OverriddenCoilReadClient(transport, new byte[responseLength]);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ReadCoilsAsBoolArrayAsync(1, 0, 9, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadCoilsAsBoolArrayAsyncDecodesBitsInOrderAcrossBytes()
    {
        using var transport = new ReadResponseRtuClient(new byte[] { 0x81, 0x02 });
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);

        var values = await client.ReadCoilsAsBoolArrayAsync(1, 0, 10, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { true, false, false, false, false, false, false, true, false, true }, values);
    }

    [Fact]
    public async Task PackedBitResponseValidationRunsInsideTheRetryPolicy()
    {
        using var transport = new ReadResponseRtuClient(new byte[] { 0x00, 0x00 }, new byte[] { 0x01 });
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(1), transport);

        var values = await client.ReadCoilsAsBoolArrayAsync(1, 0, 1, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { true }, values);
        Assert.Equal(2, transport.RequestCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RegisterReadsRejectOversizedResponses(bool readInputRegisters, bool useTypedRead)
    {
        using var transport = new ReadResponseRtuClient(new byte[] { 0x12, 0x34, 0x56, 0x78 });
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;
        Task ReadRegisters() => (readInputRegisters, useTypedRead) switch
        {
            (false, false) => client.ReadHoldingRegistersAsync(1, 0, 1, token),
            (false, true) => client.ReadHoldingRegistersAsync<ushort>(1, 0, 1, token),
            (true, false) => client.ReadInputRegistersAsync(1, 0, 1, token),
            (true, true) => client.ReadInputRegistersAsync<ushort>(1, 0, 1, token)
        };

        await Assert.ThrowsAsync<InvalidDataException>(ReadRegisters);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(126, 63)]
    [InlineData(ushort.MaxValue, int.MaxValue)]
    public async Task RegisterReadsRejectOutOfRangeQuantitiesBeforeSending(ushort quantity, int count)
    {
        using var transport = new ReadResponseRtuClient(new byte[] { 0x12, 0x34 });
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("quantity", () =>
            client.ReadHoldingRegistersAsync(1, 0, quantity, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("quantity", () =>
            client.ReadInputRegistersAsync(1, 0, quantity, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("count", () =>
            client.ReadHoldingRegistersAsync<uint>(1, 0, count, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("count", () =>
            client.ReadInputRegistersAsync<uint>(1, 0, count, token));
        Assert.Equal(0, transport.RequestCount);
    }

    [Fact]
    public async Task TypedRegisterReadsRejectIncompleteRegistersAndIncompatibleLayouts()
    {
        using var transport = new ReadResponseRtuClient(new byte[8]);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("count", () =>
            client.ReadHoldingRegistersAsync<byte>(1, 0, 3, token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ReadInputRegistersAsync<RegisterFlagTriple>(1, 0, 2, token));
        Assert.Equal(0, transport.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedRegisterReadsPreserveEndiannessAtTheProtocolLimit(bool readInputRegisters)
    {
        var payload = new byte[250];
        payload[0] = 0x12;
        payload[1] = 0x34;
        payload[^2] = 0x56;
        payload[^1] = 0x78;
        using var transport = new ReadResponseRtuClient(payload);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        client.Initialize(new UnusedSerialPort(), ModbusEndianness.BigEndian);
        var token = TestContext.Current.CancellationToken;

        var values = await (readInputRegisters
            ? client.ReadInputRegistersAsync<ushort>(1, 0, 125, token)
            : client.ReadHoldingRegistersAsync<ushort>(1, 0, 125, token));

        Assert.Equal(125, values.Length);
        Assert.Equal((ushort)0x1234, values[0]);
        Assert.Equal((ushort)0x5678, values[^1]);
    }

    [Theory]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 2)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 4)]
    [InlineData(ModbusFunctionCode.ReadInputRegisters, 2)]
    [InlineData(ModbusFunctionCode.ReadInputRegisters, 4)]
    [InlineData(ModbusFunctionCode.ReadWriteMultipleRegisters, 2)]
    [InlineData(ModbusFunctionCode.ReadWriteMultipleRegisters, 4)]
    public async Task TypedRegisterReadsPreserveTheOrderOfSingleByteValues(ModbusFunctionCode operation, int count)
    {
        var payload = new byte[count];
        payload[0] = 1;
        using var transport = new ReadResponseRtuClient(payload);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var endianness = BitConverter.IsLittleEndian ? ModbusEndianness.BigEndian : ModbusEndianness.LittleEndian;
        client.Initialize(new UnusedSerialPort(), endianness);

        var values = await ReadTestRegisterValuesAsync<bool>(client, operation, count, TestContext.Current.CancellationToken);

        Assert.Equal(count, values.Length);
        Assert.True(values[0]);
        Assert.All(values.Skip(1), value => Assert.False(value));
        var request = Assert.Single(transport.Requests);
        Assert.Equal((byte)operation, request[0]);
        Assert.Equal((ushort)(count / 2), BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3, 2)));
    }

    [Theory]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters)]
    [InlineData(ModbusFunctionCode.ReadInputRegisters)]
    [InlineData(ModbusFunctionCode.ReadWriteMultipleRegisters)]
    public async Task TypedRegisterReadsRequestOneRegisterPerCharAndDecodeByteOrder(ModbusFunctionCode operation)
    {
        byte[] payload = BitConverter.IsLittleEndian ? [0x12, 0x34, 0x56, 0x78] : [0x34, 0x12, 0x78, 0x56];
        using var transport = new ReadResponseRtuClient(payload);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var endianness = BitConverter.IsLittleEndian ? ModbusEndianness.BigEndian : ModbusEndianness.LittleEndian;
        client.Initialize(new UnusedSerialPort(), endianness);

        var values = await ReadTestRegisterValuesAsync<char>(client, operation, 2, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { '\u1234', '\u5678' }, values);
        var request = Assert.Single(transport.Requests);
        Assert.Equal((byte)operation, request[0]);
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3, 2)));
    }

    [Theory]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters)]
    [InlineData(ModbusFunctionCode.ReadInputRegisters)]
    [InlineData(ModbusFunctionCode.ReadWriteMultipleRegisters)]
    public async Task TypedRegisterReadsPreserveFloatingPointValues(ModbusFunctionCode operation)
    {
        const float single = 12.5f;
        const double wide = -12.25;
        var singleBytes = BitConverter.GetBytes(single);
        var wideBytes = BitConverter.GetBytes(wide);
        Array.Reverse(singleBytes);
        Array.Reverse(wideBytes);
        using var transport = new ReadResponseRtuClient(singleBytes, wideBytes);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var endianness = BitConverter.IsLittleEndian ? ModbusEndianness.BigEndian : ModbusEndianness.LittleEndian;
        client.Initialize(new UnusedSerialPort(), endianness);
        var token = TestContext.Current.CancellationToken;

        Assert.Equal(single, Assert.Single(await ReadTestRegisterValuesAsync<float>(client, operation, 1, token)));
        Assert.Equal(wide, Assert.Single(await ReadTestRegisterValuesAsync<double>(client, operation, 1, token)));
    }

    private static Task<T[]> ReadTestRegisterValuesAsync<T>(RetryModbusRtuClient client, ModbusFunctionCode operation,
        int count, CancellationToken cancellationToken) where T : unmanaged
    {
        return operation switch
        {
            ModbusFunctionCode.ReadHoldingRegisters => client.ReadHoldingRegistersAsync<T>(1, 0, count, cancellationToken),
            ModbusFunctionCode.ReadInputRegisters => client.ReadInputRegistersAsync<T>(1, 0, count, cancellationToken),
            ModbusFunctionCode.ReadWriteMultipleRegisters =>
                client.ReadWriteMultipleRegistersAsync<T, ushort>(1, 0, count, 4, new ushort[1], cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(248)]
    [InlineData(256)]
    public async Task WriteMultipleRegistersRejectsInvalidPayloadLengthsBeforeSending(int byteCount)
    {
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;
        var dataset = new byte[byteCount];

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("dataset", () =>
            client.WriteMultipleRegistersAsync((byte)1, (ushort)0, dataset, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("dataset", () =>
            client.WriteMultipleRegistersAsync<byte>(1, 0, dataset, token));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task WriteMultipleRegistersRejectsAddressRangesThatCrossTheLimit()
    {
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.WriteMultipleRegistersAsync((byte)1, ushort.MaxValue, new byte[4], token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.WriteMultipleRegistersAsync<uint>(1, ushort.MaxValue, new uint[1], token));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteMultipleRegistersAcceptsTheProtocolLimitAtTheEndOfTheAddressSpace(bool typedWrite)
    {
        const ushort startingAddress = ushort.MaxValue - 123 + 1;
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        if (typedWrite)
        {
            await client.WriteMultipleRegistersAsync<ushort>(1, startingAddress, new ushort[123], token);
        }
        else
        {
            await client.WriteMultipleRegistersAsync((byte)1, startingAddress, new byte[246], token);
        }

        var request = Assert.Single(transport.Requests);
        Assert.Equal((byte)ModbusFunctionCode.WriteMultipleRegisters, request[0]);
        Assert.Equal(startingAddress, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(1, 2)));
        Assert.Equal((ushort)123, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3, 2)));
        Assert.Equal((byte)246, request[5]);
        Assert.Equal(246, request.Length - 6);
        Assert.True(client.LastAccessTime > DateTime.MinValue);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    public async Task RegisterWritesKeepSingleByteValuesInOrder(int count, bool readBack)
    {
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        var endianness = BitConverter.IsLittleEndian ? ModbusEndianness.BigEndian : ModbusEndianness.LittleEndian;
        client.Initialize(new UnusedSerialPort(), endianness);
        var dataset = new bool[count];
        dataset[0] = true;
        var expected = new byte[count];
        expected[0] = 1;

        await WriteTestRegistersAsync(client, dataset, readBack, TestContext.Current.CancellationToken);

        var dataOffset = readBack ? 10 : 6;
        Assert.Equal(expected, Assert.Single(transport.Requests)[dataOffset..]);
        Assert.True(dataset[0]);
        Assert.All(dataset.Skip(1), value => Assert.False(value));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(8, false)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    [InlineData(8, true)]
    public async Task RegisterWritesUseTheActualValueWidthForByteOrderOnEachRetry(int elementSize, bool readBack)
    {
        using var transport = new WriteRequestRtuClient(failFirstAttempt: true);
        var policy = Policy.Handle<IOException>().RetryAsync(1);
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { WriteRetryPolicy = policy };
        var endianness = BitConverter.IsLittleEndian ? ModbusEndianness.BigEndian : ModbusEndianness.LittleEndian;
        client.Initialize(new UnusedSerialPort(), endianness);
        var token = TestContext.Current.CancellationToken;
        if (elementSize == sizeof(char))
        {
            char[] dataset = ['\u1234'];
            await WriteTestRegistersAsync(client, dataset, readBack, token);
            Assert.Equal('\u1234', Assert.Single(dataset));
        }
        else if (elementSize == sizeof(uint))
        {
            uint[] dataset = [0x12345678];
            await WriteTestRegistersAsync(client, dataset, readBack, token);
            Assert.Equal(0x12345678u, Assert.Single(dataset));
        }
        else
        {
            ulong[] dataset = [0x123456789abcdef0];
            await WriteTestRegistersAsync(client, dataset, readBack, token);
            Assert.Equal(0x123456789abcdef0ul, Assert.Single(dataset));
        }

        byte[] bigEndianBytes = [0x12, 0x34, 0x56, 0x78, 0x9a, 0xbc, 0xde, 0xf0];
        var expected = bigEndianBytes[..elementSize];
        if (!BitConverter.IsLittleEndian)
        {
            Array.Reverse(expected);
        }
        Assert.Equal(2, transport.Requests.Count);
        var dataOffset = readBack ? 10 : 6;
        Assert.All(transport.Requests, request => Assert.Equal(expected, request[dataOffset..]));
    }

    [Theory]
    [InlineData(ModbusFunctionCode.WriteSingleRegister, false)]
    [InlineData(ModbusFunctionCode.WriteMultipleRegisters, false)]
    [InlineData(ModbusFunctionCode.WriteMultipleRegisters, true)]
    [InlineData(ModbusFunctionCode.ReadWriteMultipleRegisters, false)]
    [InlineData(ModbusFunctionCode.ReadWriteMultipleRegisters, true)]
    public async Task RegisterWritesKeepTheOriginalDataWhileQueuedAndOnRetry(ModbusFunctionCode functionCode,
        bool typedPayload)
    {
        byte[] rawValues = [0x12, 0x34];
        ushort[] typedValues = [0x1234];
        using var transport = new WriteRequestRtuClient(failFirstAttempt: true);
        var policy = Policy.Handle<IOException>().RetryAsync(1, onRetry: (_, _) =>
        {
            rawValues[0] = 0x90;
            typedValues[0] = 0x9012;
        });
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { WriteRetryPolicy = policy };
        client.Initialize(new UnusedSerialPort(), ModbusEndianness.BigEndian);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var acquiredLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = client.ExecuteAsync(_ =>
        {
            acquiredLock.SetResult();
            return releaseLock.Task;
        }, cancellationToken: token);

        Task write;
        try
        {
            await acquiredLock.Task.WaitAsync(token);
            write = (functionCode, typedPayload) switch
            {
                (ModbusFunctionCode.WriteSingleRegister, _) =>
                    client.WriteSingleRegisterAsync(1, 5, rawValues, token),
                (ModbusFunctionCode.WriteMultipleRegisters, false) =>
                    client.WriteMultipleRegistersAsync((byte)1, (ushort)5, rawValues, token),
                (ModbusFunctionCode.WriteMultipleRegisters, true) =>
                    client.WriteMultipleRegistersAsync(1, 5, typedValues, token),
                (ModbusFunctionCode.ReadWriteMultipleRegisters, false) =>
                    client.ReadWriteMultipleRegistersAsync(1, 0, 1, 5, rawValues, token),
                (ModbusFunctionCode.ReadWriteMultipleRegisters, true) =>
                    client.ReadWriteMultipleRegistersAsync<ushort, ushort>(1, 0, 1, 5, typedValues, token),
                _ => throw new ArgumentOutOfRangeException(nameof(functionCode))
            };
            rawValues[0] = 0x56;
            typedValues[0] = 0x5678;
        }
        finally
        {
            releaseLock.SetResult();
            await active.WaitAsync(token);
        }

        await write.WaitAsync(token);
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, request => Assert.Equal(new byte[] { 0x12, 0x34 }, request[^2..]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task WriteSingleRegisterRejectsInvalidByteCountsBeforeRetrying(int length)
    {
        using var transport = new WriteRequestRtuClient();
        var retries = 0;
        var policy = Policy.Handle<ArgumentOutOfRangeException>().RetryAsync(1, (_, _) => retries++);
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("value", () =>
            client.WriteSingleRegisterAsync(1, 0, new byte[length], TestContext.Current.CancellationToken));

        Assert.Empty(transport.Requests);
        Assert.Equal(0, retries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisterWritesRejectLayoutsThatCannotBeConvertedSafely(bool readBack)
    {
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            WriteTestRegistersAsync(client, new RegisterFlagTriple[2], readBack,
                TestContext.Current.CancellationToken));
        Assert.Empty(transport.Requests);
    }

    private static async Task WriteTestRegistersAsync<T>(RetryModbusRtuClient client, T[] dataset, bool readBack,
        CancellationToken cancellationToken) where T : unmanaged
    {
        if (readBack)
        {
            var result = await client.ReadWriteMultipleRegistersAsync<ushort, T>(1, 0, 1, 5, dataset, cancellationToken);
            Assert.Equal((ushort)0x3333, Assert.Single(result));
        }
        else
        {
            await client.WriteMultipleRegistersAsync<T>(1, 5, dataset, cancellationToken);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1969)]
    [InlineData(2041)]
    public async Task WriteMultipleCoilsRejectsInvalidQuantitiesBeforeSending(int quantity)
    {
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("values", () =>
            client.WriteMultipleCoilsAsync(1, 0, new bool[quantity], TestContext.Current.CancellationToken));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task WriteMultipleCoilsRejectsMissingValuesBeforeSending()
    {
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);

        await Assert.ThrowsAsync<ArgumentNullException>("values", () =>
            client.WriteMultipleCoilsAsync(1, 0, null!, TestContext.Current.CancellationToken));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(65535, 2)]
    [InlineData(65536, 1)]
    public async Task WriteMultipleCoilsRejectsInvalidAddressRangesBeforeSending(int address, int quantity)
    {
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("startingAddress", () =>
            client.WriteMultipleCoilsAsync(1, address, new bool[quantity], TestContext.Current.CancellationToken));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task WriteMultipleCoilsPacksTheProtocolLimitAtTheEndOfTheAddressSpace()
    {
        const ushort quantity = 1968;
        const ushort address = ushort.MaxValue - quantity + 1;
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        var values = new bool[quantity];
        values[0] = values[7] = values[8] = values[^1] = true;

        await client.WriteMultipleCoilsAsync(1, address, values, TestContext.Current.CancellationToken);

        var request = Assert.Single(transport.Requests);
        Assert.Equal((byte)ModbusFunctionCode.WriteMultipleCoils, request[0]);
        Assert.Equal(address, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(1, 2)));
        Assert.Equal(quantity, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3, 2)));
        Assert.Equal((byte)246, request[5]);
        Assert.Equal(246, request.Length - 6);
        Assert.Equal((byte)0x81, request[6]);
        Assert.Equal((byte)0x01, request[7]);
        Assert.Equal((byte)0x80, request[^1]);
        Assert.True(client.LastAccessTime > DateTime.MinValue);
    }

    [Fact]
    public async Task WriteMultipleCoilsRetriesWithTheOriginalValuesAndZeroPadding()
    {
        using var transport = new WriteRequestRtuClient(failFirstAttempt: true);
        bool[] values = [true, false, true, false, false, false, false, true, true, false];
        var policy = Policy.Handle<IOException>().RetryAsync(1, onRetry: (_, _) => Array.Fill(values, false));
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { WriteRetryPolicy = policy };

        await client.WriteMultipleCoilsAsync(1, 0, values, TestContext.Current.CancellationToken);

        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal(new byte[] { 0x85, 0x01 }, transport.Requests[0][6..]);
        Assert.Equal(transport.Requests[0], transport.Requests[1]);
    }

    [Fact]
    public async Task UnconfirmedWritesAreNotRetriedByTheReadPolicy()
    {
        using var transport = new WriteRequestRtuClient(failFirstAttempt: true);
        var policy = Policy.Handle<IOException>().RetryAsync(1);
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport);

        var failure = await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() =>
            client.WriteSingleRegisterAsync(1, 5, (ushort)1, TestContext.Current.CancellationToken));

        Assert.IsType<IOException>(failure.InnerException);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task AnOptedInWriteRetryFinishesBeforeTheNextWrite()
    {
        using var transport = new WriteRequestRtuClient(failFirstAttempt: true);
        var waitingToRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = Policy.Handle<IOException>().RetryAsync(1, async (_, _) =>
        {
            waitingToRetry.SetResult();
            await releaseRetry.Task;
        });
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { WriteRetryPolicy = policy };
        var token = TestContext.Current.CancellationToken;
        var first = client.WriteSingleRegisterAsync(1, 5, new byte[] { 0, 1 }, token);
        Task? second = null;
        try
        {
            await waitingToRetry.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            second = client.WriteSingleRegisterAsync(1, 5, new byte[] { 0, 2 }, token);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            releaseRetry.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(3), token);
            if (second is not null) await second.WaitAsync(TimeSpan.FromSeconds(3), token);
        }

        Assert.Equal(3, transport.Requests.Count);
        Assert.Equal(transport.Requests[0], transport.Requests[1]);
        Assert.NotEqual(transport.Requests[1], transport.Requests[2]);
    }

    [Fact]
    public async Task QueuedCoilWriteUsesValuesCapturedBeforeWaitingForTheClientLock()
    {
        using var transport = new WriteRequestRtuClient();
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var acquiredLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = client.ExecuteAsync(_ =>
        {
            acquiredLock.SetResult();
            return releaseLock.Task;
        }, cancellationToken: deadline.Token);

        Task write;
        try
        {
            await acquiredLock.Task.WaitAsync(deadline.Token);
            bool[] values = [true, false];
            write = client.WriteMultipleCoilsAsync(1, 0, values, deadline.Token);
            values[0] = false;
            values[1] = true;
        }
        finally
        {
            releaseLock.SetResult();
            await active.WaitAsync(deadline.Token);
        }

        await write.WaitAsync(deadline.Token);
        Assert.Equal(new byte[] { 0x01 }, Assert.Single(transport.Requests)[6..]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(126)]
    public async Task ReadWriteMultipleRegistersRejectsInvalidReadQuantitiesBeforeSending(ushort quantity)
    {
        using var transport = new ReadResponseRtuClient(new byte[2]);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("readQuantity", () =>
            client.ReadWriteMultipleRegistersAsync(1, 0, quantity, 0, new byte[2], token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("readCount", () =>
            client.ReadWriteMultipleRegistersAsync<ushort, ushort>(1, 0, quantity, 0, new ushort[1], token));
        Assert.Equal(0, transport.RequestCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(244)]
    [InlineData(256)]
    public async Task ReadWriteMultipleRegistersRejectsInvalidWriteLengthsBeforeSending(int byteCount)
    {
        using var transport = new ReadResponseRtuClient(new byte[2]);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;
        var dataset = new byte[byteCount];

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("dataset", () =>
            client.ReadWriteMultipleRegistersAsync(1, 0, 1, 0, dataset, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("dataset", () =>
            client.ReadWriteMultipleRegistersAsync<ushort, byte>(1, 0, 1, 0, dataset, token));
        Assert.Equal(0, transport.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadWriteMultipleRegistersRejectsAddressRangesThatCrossTheLimit(bool checkWriteAddress)
    {
        using var transport = new ReadResponseRtuClient(new byte[4]);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;
        var readAddress = checkWriteAddress ? (ushort)0 : ushort.MaxValue;
        var writeAddress = checkWriteAddress ? ushort.MaxValue : (ushort)0;
        var parameterName = checkWriteAddress ? "writeStartingAddress" : "readStartingAddress";

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameterName, () =>
            client.ReadWriteMultipleRegistersAsync(1, readAddress, 2, writeAddress, new byte[4], token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameterName, () =>
            client.ReadWriteMultipleRegistersAsync<uint, uint>(1, readAddress, 1, writeAddress, new uint[1], token));
        Assert.Equal(0, transport.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadWriteMultipleRegistersRejectsAnOversizedResponseWithoutRepeatingTheWrite(bool useTypedRead)
    {
        using var transport = new ReadResponseRtuClient(new byte[4], new byte[2]);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(1), transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidDataException>(() => useTypedRead
            ? client.ReadWriteMultipleRegistersAsync<ushort, ushort>(1, 0, 1, 0, new ushort[1], token)
            : client.ReadWriteMultipleRegistersAsync(1, 0, 1, 0, new byte[2], token));
        Assert.Equal(1, transport.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadWriteMultipleRegistersAcceptsTheProtocolLimits(bool useTypedRead)
    {
        const ushort readAddress = ushort.MaxValue - 125 + 1;
        const ushort writeAddress = ushort.MaxValue - 121 + 1;
        using var transport = new RegisterResponseRtuClient(failFirstAttempt: false, readPayload: new byte[250]);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport);
        var token = TestContext.Current.CancellationToken;

        if (useTypedRead)
        {
            var result = await client.ReadWriteMultipleRegistersAsync<ushort, ushort>(
                1, readAddress, 125, writeAddress, new ushort[121], token);
            Assert.Equal(125, result.Length);
        }
        else
        {
            var result = await client.ReadWriteMultipleRegistersAsync(1, readAddress, 125, writeAddress, new byte[242], token);
            Assert.Equal(250, result.Length);
        }

        Assert.Equal(242, Assert.Single(transport.WritePayloads).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadWriteMultipleRegistersAsyncPreservesCallerDataAndWriteBytes(bool retry)
    {
        using var transport = new RegisterResponseRtuClient(retry);
        var policy = Policy.Handle<IOException>().RetryAsync(retry ? 1 : 0);
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { WriteRetryPolicy = policy };
        var endianness = BitConverter.IsLittleEndian ? ModbusEndianness.BigEndian : ModbusEndianness.LittleEndian;
        client.Initialize(new UnusedSerialPort(), endianness);
        ushort[] dataset = [0x1234];

        var result = await client.ReadWriteMultipleRegistersAsync<ushort, ushort>(
            1, 0, 1, 1, dataset, TestContext.Current.CancellationToken);

        byte[] expectedWriteBytes = BitConverter.IsLittleEndian ? [0x12, 0x34] : [0x34, 0x12];
        Assert.Equal(retry ? 2 : 1, transport.WritePayloads.Count);
        Assert.All(transport.WritePayloads, payload => Assert.Equal(expectedWriteBytes, payload));
        Assert.Equal(new ushort[] { 0x1234 }, dataset);
        Assert.Equal(new ushort[] { 0x3333 }, result);
    }

    [Fact]
    public async Task FailedOpenLeavesThePreviousPortUsable()
    {
        using var transport = new ModbusRtuClient();
        using var workingPort = new TrackingSerialPort("COM1");
        using var unavailablePort = new TrackingSerialPort("COM2", failOpen: true);
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        client.Connect(workingPort);

        Assert.Throws<IOException>(() => client.Connect(unavailablePort));

        Assert.True(client.IsConnected);
        client.Execute(port => Assert.Same(workingPort, port));
        await client.WriteSingleCoilAsync(0, 0, true, TestContext.Current.CancellationToken);
        Assert.Equal(1, workingPort.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectValidatesConfiguredDataBitsBeforeOpeningThePort(bool overridePortName)
    {
        const string unavailablePort = "unused-serial-port-for-test";
        using var transport = new ModbusRtuClient();
        var options = new ModbusRtuClientOptions
        {
            PortName = overridePortName ? string.Empty : unavailablePort,
            DataBits = 9
        };
        var client = new RetryModbusRtuClient(options, Policy.Handle<IOException>().RetryAsync(0), transport);
        Action connect = overridePortName ? () => client.Connect(unavailablePort) : client.Connect;

        Assert.Throws<ArgumentOutOfRangeException>(nameof(options.DataBits), connect);
        Assert.Equal(overridePortName ? string.Empty : unavailablePort, options.PortName);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public void PortAppliesConfiguredSettingsAndKeepsTheExplicitPortName()
    {
        var options = new ModbusRtuClientOptions
        {
            PortName = "configured-port",
            BaudRate = 19200,
            Parity = Parity.Even,
            DataBits = 7,
            StopBits = StopBits.Two,
            ReadTimeout = 125,
            WriteTimeout = 350,
            NewLine = "\n",
            Encoding = "utf-8",
            Handshake = Handshake.XOnXOff,
            RtsEnable = true,
            DtrEnable = true,
            ReadBufferSize = 8192,
            WriteBufferSize = 4096
        };

        using var port = new ModbusRtuSerialPort("explicit-port", options);

        Assert.Equal("explicit-port", port.PortName);
        Assert.Equal("configured-port", options.PortName);
        Assert.Equal(options.BaudRate, port.BaudRate);
        Assert.Equal(options.Parity, port.Parity);
        Assert.Equal(options.DataBits, port.DataBits);
        Assert.Equal(options.StopBits, port.StopBits);
        Assert.Equal(options.ReadTimeout, port.ReadTimeout);
        Assert.Equal(options.WriteTimeout, port.WriteTimeout);
        Assert.Equal(options.NewLine, port.NewLine);
        Assert.Equal(options.Encoding, port.Encoding.WebName);
        Assert.Equal(options.Handshake, port.Handshake);
        Assert.Equal(options.RtsEnable, port.RtsEnable);
        Assert.Equal(options.DtrEnable, port.DtrEnable);
        Assert.Equal(options.ReadBufferSize, port.ReadBufferSize);
        Assert.Equal(options.WriteBufferSize, port.WriteBufferSize);
    }

    [Fact]
    public async Task InitializeUpdatesThePortPassedToRawCallbacks()
    {
        using var transport = new ModbusRtuClient();
        using var firstPort = new TrackingSerialPort("COM1");
        using var secondPort = new TrackingSerialPort("COM2");
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        client.Connect(firstPort);
        client.Initialize(secondPort, ModbusEndianness.LittleEndian);

        client.Execute(port => Assert.Same(secondPort, port));
        var currentPort = await client.ExecuteAsync((port, _) => Task.FromResult(port),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Same(secondPort, currentPort);
        Assert.True(firstPort.Opened);
    }

    [Fact]
    public async Task CloseClearsTheConnectionAndLeavesTheExternalPortOpen()
    {
        using var transport = new ModbusRtuClient();
        using var externalPort = new TrackingSerialPort("COM1");
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        client.Connect(externalPort);

        client.Close();
        client.Close();

        Assert.False(((IModbusClient)client).IsConnected);
        Assert.True(externalPort.Opened);
        Assert.Throws<InvalidOperationException>(() => client.Execute(_ => Assert.Fail("Unexpected serial port.")));
        var currentPort = await client.ExecuteAsync((port, _) => Task.FromResult(port),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(currentPort);

        client.Initialize(externalPort, ModbusEndianness.LittleEndian);
        Assert.True(client.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionChangesWaitForAnActiveRequest(bool initialize)
    {
        using var transport = new ModbusRtuClient();
        using var port = new TrackingSerialPort("COM1");
        var client = new RetryModbusRtuClient(
            new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = client.ExecuteAsync((_, _) =>
        {
            requestStarted.SetResult();
            return finishRequest.Task;
        }, cancellationToken: deadline.Token);
        await requestStarted.Task.WaitAsync(deadline.Token);

        Action changeConnection = initialize ? () => client.Initialize(port, ModbusEndianness.LittleEndian) : client.Close;
        var change = Task.Run(() =>
        {
            changeStarted.SetResult();
            changeConnection();
        }, deadline.Token);

        try
        {
            await changeStarted.Task.WaitAsync(deadline.Token);
            var observation = Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token);
            Assert.Same(observation, await Task.WhenAny(change, observation));
        }
        finally
        {
            finishRequest.SetResult();
            await request.WaitAsync(deadline.Token);
            await change.WaitAsync(deadline.Token);
            client.Close();
        }
    }

    [Fact]
    [Trait("Category", "Hardware")]
    public void Test_Connect()
    {
        var retryPolicy = Policy
            .Handle<Exception>()
            .WaitAndRetryAsync(retryCount: 5, _ => TimeSpan.FromMilliseconds(1));
        var portName = System.IO.Ports.SerialPort.GetPortNames().LastOrDefault();
        Assert.NotNull(portName);
        var modbusRtuClient = new RetryModbusRtuClient(new ModbusRtuClientOptions
            {
                PortName = portName,
                BaudRate = 9600,
                DataBits = 8,
                Parity = Parity.None,
                StopBits = StopBits.One,
                Endian = ModbusEndianness.BigEndian,
                ReadTimeout = 2000
            }, retryPolicy,
            new ModbusRtuClient());
        modbusRtuClient.Connect();
    }

    private sealed class TimingRtuClient(ModbusRtuClient transport)
        : RetryModbusRtuClient(new ModbusRtuClientOptions(), Policy.Handle<IOException>().RetryAsync(0), transport)
    {
        public void SetPreviousAccessTime(DateTime value) => LastAccessTime = value;
    }

    private sealed class CountingRtuClient : ModbusRtuClient
    {
        public int RequestCount { get; private set; }

        protected override Task<Memory<byte>> TransceiveFrameAsync(byte unitIdentifier,
            ModbusFunctionCode functionCode, Action<ExtendedBinaryWriter> extendFrame,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestCount++;
            return Task.FromResult(Memory<byte>.Empty);
        }
    }

    private sealed class ReusingCoilResponseRtuClient : ModbusRtuClient
    {
        private readonly byte[] _response = [(byte)ModbusFunctionCode.ReadCoils, 1, 0];

        protected override Task<Memory<byte>> TransceiveFrameAsync(byte unitIdentifier,
            ModbusFunctionCode functionCode, Action<ExtendedBinaryWriter> extendFrame,
            CancellationToken cancellationToken = default)
        {
            _response[2]++;
            return Task.FromResult(_response.AsMemory());
        }
    }

    private struct RegisterFlagTriple
    {
        public bool First { get; set; }
        public bool Second { get; set; }
        public bool Third { get; set; }
    }

    private sealed class WriteRequestRtuClient(bool failFirstAttempt = false) : ModbusRtuClient
    {
        public List<byte[]> Requests { get; } = [];

        protected override Task<Memory<byte>> TransceiveFrameAsync(byte unitIdentifier,
            ModbusFunctionCode functionCode, Action<ExtendedBinaryWriter> extendFrame,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new MemoryStream();
            using var writer = new ExtendedBinaryWriter(stream);
            extendFrame(writer);
            var request = stream.ToArray();
            Requests.Add(request);
            if (failFirstAttempt && Requests.Count == 1)
            {
                throw new IOException("Simulated transport failure.");
            }

            if (functionCode == ModbusFunctionCode.ReadWriteMultipleRegisters)
            {
                byte[] response = [(byte)functionCode, 2, 0x33, 0x33];
                return Task.FromResult(response.AsMemory());
            }

            return Task.FromResult(request.AsMemory(0, 5));
        }
    }

    private sealed class ReadResponseRtuClient(params byte[][] payloads) : ModbusRtuClient
    {
        public List<byte[]> Requests { get; } = [];
        public int RequestCount => Requests.Count;

        protected override Task<Memory<byte>> TransceiveFrameAsync(byte unitIdentifier,
            ModbusFunctionCode functionCode, Action<ExtendedBinaryWriter> extendFrame,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = payloads[RequestCount];
            using var stream = new MemoryStream();
            using var writer = new ExtendedBinaryWriter(stream);
            extendFrame(writer);
            Requests.Add(stream.ToArray());
            byte[] response = [(byte)functionCode, checked((byte)payload.Length), .. payload];
            return Task.FromResult(response.AsMemory());
        }
    }

    private sealed class OverriddenCoilReadClient(ModbusRtuClient transport, byte[] payload)
        : RetryModbusRtuClient(new ModbusRtuClientOptions(), Policy.Handle<InvalidDataException>().RetryAsync(0), transport)
    {
        public override Task<Memory<byte>> ReadCoilsAsync(int unitIdentifier, int startingAddress, int quantity,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(payload.AsMemory());
        }
    }

    private sealed class RegisterResponseRtuClient(bool failFirstAttempt, byte[]? readPayload = null) : ModbusRtuClient
    {
        public List<byte[]> WritePayloads { get; } = [];

        protected override Task<Memory<byte>> TransceiveFrameAsync(byte unitIdentifier,
            ModbusFunctionCode functionCode, Action<ExtendedBinaryWriter> extendFrame,
            CancellationToken cancellationToken = default)
        {
            using var request = new MemoryStream();
            using var writer = new ExtendedBinaryWriter(request);
            extendFrame(writer);
            const int writeDataOffset = 10;
            WritePayloads.Add(request.ToArray()[writeDataOffset..]);

            if (failFirstAttempt && WritePayloads.Count == 1)
            {
                throw new IOException("Simulated transport failure.");
            }

            byte[] payload = readPayload ?? [0x33, 0x33];
            byte[] response = [(byte)functionCode, checked((byte)payload.Length), .. payload];
            return Task.FromResult(response.AsMemory());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosePreventsAnEarlierRequestFromReopeningThePort(bool reconnectAlreadyStarted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var transport = new ModbusRtuClient();
        using var port = new TrackingSerialPort("Test");
        using var resumeRetry = new ManualResetEventSlim();
        var retryPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var reconnects = 0;
        RetryModbusRtuClient client = null!;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ =>
        {
            if (!reconnectAlreadyStarted) PauseRetry();
            return TimeSpan.Zero;
        }, () =>
        {
            reconnects++;
            if (reconnectAlreadyStarted) PauseRetry();
            client.Initialize(port, ModbusEndianness.LittleEndian);
        });
        client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { CallbackRetryPolicy = policy };
        client.Initialize(port, ModbusEndianness.LittleEndian);

        var pending = Task.Run(() => client.ExecuteAsync(_ =>
        {
            attempts++;
            return Task.FromException(new IOException("Simulated transport failure."));
        }, cancellationToken: deadline.Token), deadline.Token);
        try
        {
            await retryPaused.Task.WaitAsync(deadline.Token);
            client.Close();
            Assert.False(client.IsConnected);
        }
        finally
        {
            resumeRetry.Set();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pending.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.False(client.IsConnected);
        Assert.Equal(1, attempts);
        Assert.Equal(reconnectAlreadyStarted ? 1 : 0, reconnects);

        var closedFailure = new IOException("Simulated disconnected transport.");
        var failure = await Assert.ThrowsAsync<IOException>(() => client.ExecuteAsync(
            _ => Task.FromException(closedFailure), cancellationToken: deadline.Token));
        Assert.Same(closedFailure, failure);
        Assert.False(client.IsConnected);
        Assert.Equal(reconnectAlreadyStarted ? 1 : 0, reconnects);

        client.Initialize(port, ModbusEndianness.LittleEndian);
        Assert.True(client.IsConnected);
        await client.ExecuteAsync(_ => Task.CompletedTask, cancellationToken: deadline.Token);
        client.Close();

        void PauseRetry()
        {
            retryPaused.SetResult();
            resumeRetry.Wait(deadline.Token);
        }
    }

    private sealed class UnusedSerialPort : IModbusRtuSerialPort
    {
        public string PortName => "Test";
        public bool IsOpen => true;

        public void Open() => throw new NotSupportedException();
        public void Close() => throw new NotSupportedException();
        public int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => throw new NotSupportedException();
        public void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class WithheldRtuReplyPort : IModbusRtuSerialPort
    {
        public TaskCompletionSource Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PortName => "Test";
        public bool IsOpen { get; private set; }
        public void Open() => IsOpen = true;
        public void Close() => IsOpen = false;
        public int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 0;
        }

        public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            Dispatched.SetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class TrackingSerialPort(string portName, bool failOpen = false)
        : ModbusRtuSerialPort(portName, 9600, Parity.None), IModbusRtuSerialPort
    {
        public bool Opened { get; private set; }
        public int Writes { get; private set; }

        bool IModbusRtuSerialPort.IsOpen => Opened;

        void IModbusRtuSerialPort.Open()
        {
            if (failOpen)
            {
                throw new IOException("Simulated failure opening the port.");
            }

            Opened = true;
        }

        void IModbusRtuSerialPort.Close()
        {
            Opened = false;
        }

        Task IModbusRtuSerialPort.WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.True(Opened);
            Writes++;
            return Task.CompletedTask;
        }
    }
}
