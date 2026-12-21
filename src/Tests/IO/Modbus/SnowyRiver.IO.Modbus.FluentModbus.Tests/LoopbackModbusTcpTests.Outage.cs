using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public partial class LoopbackModbusTcpTests
{
    private const byte OutageUnit = ModbusReconnectRegression.Unit;
    private const ushort UnconfirmedAddress = 160;
    private const ushort UnconfirmedValue = 0x237A;
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(550)];

    public enum OutageScenario
    {
        RecoverOnLastRetry,
        ExhaustRetries,
        CancelDuringDelay,
        CloseDuringDelay,
        CancelAfterDialStarts,
        CloseAfterDialStarts
    }

    [Theory]
    [InlineData(false, OutageScenario.RecoverOnLastRetry)]
    [InlineData(false, OutageScenario.ExhaustRetries)]
    [InlineData(false, OutageScenario.CancelDuringDelay)]
    [InlineData(false, OutageScenario.CloseDuringDelay)]
    [InlineData(false, OutageScenario.CancelAfterDialStarts)]
    [InlineData(false, OutageScenario.CloseAfterDialStarts)]
    [InlineData(true, OutageScenario.RecoverOnLastRetry)]
    [InlineData(true, OutageScenario.ExhaustRetries)]
    [InlineData(true, OutageScenario.CancelDuringDelay)]
    [InlineData(true, OutageScenario.CloseDuringDelay)]
    [InlineData(true, OutageScenario.CancelAfterDialStarts)]
    [InlineData(true, OutageScenario.CloseAfterDialStarts)]
    public async Task OutageHonorsRetryBudgetAndStopsOnCancellation(bool rtuOverTcp, OutageScenario scenario)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var requests = new ConcurrentQueue<(ModbusFunctionCode Function, ushort Address)>();
        await using var initial = new OutageServer(rtuOverTcp, 0, requests, stopAfterWrite: true);
        OutageServer? recovered = null;
        var probe = new OutageRetryProbe();
        var stopAfterDialStarts = scenario is OutageScenario.CancelAfterDialStarts or OutageScenario.CloseAfterDialStarts;
        RetryModbusTcpClientBase client = null!;
        var policy = ModbusRetryPolicies.CreateWithReconnect(RetryDelays.Length, probe.Schedule, () => probe.Connect(client));
        using var tcpTransport = rtuOverTcp ? null : new ModbusTcpClient { ConnectTimeout = 800 };
        using var rtuTransport = rtuOverTcp ? new ModbusRtuOverTcpClient { ConnectTimeout = 800 } : null;
        client = rtuOverTcp
            ? new RetryModbusRtuOverTcpClient(CreateOptions(initial.Connections), policy, rtuTransport!)
                { ConnectSocketAsync = probe.ConnectSocketAsync }
            : new RetryModbusTcpClient(CreateOptions(initial.Connections), policy, tcpTransport!)
                { ConnectSocketAsync = probe.ConnectSocketAsync };

        try
        {
            client.Connect();
            await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() =>
                client.WriteSingleRegisterAsync(OutageUnit, UnconfirmedAddress, UnconfirmedValue, token));
            Assert.Equal(1, initial.AppliedWrites);
            Assert.Equal(UnconfirmedValue, initial.SavedValue);
            Assert.Empty(probe.Attempts);
            if (stopAfterDialStarts)
                probe.HoldNextDial();
            var pending = client.ReadHoldingRegistersAsync<ushort>(OutageUnit, UnconfirmedAddress, 1, requestCancellation.Token);

            if (scenario == OutageScenario.RecoverOnLastRetry)
            {
                await probe.LastDelay.Task.WaitAsync(token);
                await Task.Delay(100, token);
                recovered = new OutageServer(rtuOverTcp, initial.Connections.Port, requests, initial.SavedValue);
                Assert.Equal(UnconfirmedValue, Assert.Single(await pending.WaitAsync(token)));
                probe.AssertAttempts(3, finalSucceeded: true);
            }
            else if (scenario == OutageScenario.ExhaustRetries)
            {
                var failure = await Record.ExceptionAsync(() => pending.WaitAsync(token));
                probe.AssertAttempts(3, finalSucceeded: false);
                Assert.Same(probe.Attempts.Last().Failure, failure);
            }
            else
            {
                var close = scenario is OutageScenario.CloseDuringDelay or OutageScenario.CloseAfterDialStarts;
                var checkpoint = stopAfterDialStarts ? probe.HeldDialStarted.Task : probe.SecondDelay.Task;
                await checkpoint.WaitAsync(token);
                if (!stopAfterDialStarts)
                    await Task.Delay(60, token);
                var elapsed = Stopwatch.StartNew();
                if (close)
                    await Task.Run(client.Close, token).WaitAsync(TimeSpan.FromMilliseconds(450), token);
                else
                    await requestCancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    pending.WaitAsync(TimeSpan.FromMilliseconds(450), token));
                elapsed.Stop();
                Assert.True(elapsed.Elapsed < TimeSpan.FromMilliseconds(450), elapsed.Elapsed.ToString());
                TestContext.Current.TestOutputHelper?.WriteLine($"stop latency={elapsed.Elapsed.TotalMilliseconds:F1} ms");
                probe.AssertAttempts(1, finalSucceeded: false, expectCanceledDial: stopAfterDialStarts);
                if (stopAfterDialStarts)
                    await probe.HeldDialCanceled.Task.WaitAsync(TimeSpan.FromMilliseconds(450), token);

                recovered = new OutageServer(rtuOverTcp, initial.Connections.Port, requests, initial.SavedValue);
                await Task.Delay(RetryDelays[1] + RetryDelays[2], token);
                Assert.Single(probe.Attempts);
                Assert.Equal(0, recovered.Connections.AcceptedCount);
                if (close)
                {
                    Assert.False(client.IsConnected);
                    Assert.Single(requests);
                    return;
                }
            }

            if (scenario != OutageScenario.RecoverOnLastRetry)
            {
                recovered ??= new OutageServer(rtuOverTcp, initial.Connections.Port, requests, initial.SavedValue);
                var retriesBefore = probe.Attempts.Count;
                Assert.Equal(UnconfirmedValue, Assert.Single(
                    await client.ReadHoldingRegistersAsync<ushort>(OutageUnit, UnconfirmedAddress, 1, token)));
                Assert.Equal(retriesBefore + 1, probe.Attempts.Count);
                Assert.Null(probe.Attempts.Last().Failure);
            }

            const ushort freshAddress = UnconfirmedAddress + 1;
            ushort[] values = [0x5321, 0x9ABC];
            await client.WriteMultipleRegistersAsync(OutageUnit, freshAddress, values, token);
            Assert.Equal(values, await client.ReadHoldingRegistersAsync<ushort>(OutageUnit, freshAddress, 2, token));
            Assert.NotNull(recovered);
            Assert.Equal(rtuOverTcp ? 2 : 1, recovered.Connections.AcceptedCount);
            Assert.Equal(0, recovered.AppliedWrites);
            Assert.Equal(
                new[]
                {
                    (ModbusFunctionCode.WriteSingleRegister, UnconfirmedAddress),
                    (ModbusFunctionCode.ReadHoldingRegisters, UnconfirmedAddress),
                    (ModbusFunctionCode.WriteMultipleRegisters, freshAddress),
                    (ModbusFunctionCode.ReadHoldingRegisters, freshAddress)
                },
                requests.ToArray());
        }
        finally
        {
            var protocol = rtuOverTcp ? "RTU over TCP" : "Modbus TCP";
            TestContext.Current.TestOutputHelper?.WriteLine($"{protocol} {scenario}: {probe.Describe()}");
            client.Close();
            if (recovered is not null)
                await recovered.DisposeAsync();
        }
    }

    private sealed class OutageServer : IAsyncDisposable
    {
        private readonly ModbusServer _server;
        private int _appliedWrites;

        public OutageServer(bool rtuOverTcp, int port,
            ConcurrentQueue<(ModbusFunctionCode Function, ushort Address)> requests,
            ushort savedValue = 0, bool stopAfterWrite = false)
        {
            Connections = new LoopbackConnections(port);
            var rtuPort = rtuOverTcp ? new RtuStreamPort(Connections) : null;
            _server = rtuOverTcp ? new ModbusRtuServer(OutageUnit) : new ModbusTcpServer();
            var tcpServer = _server as ModbusTcpServer;
            tcpServer?.AddUnit(OutageUnit);
            BinaryPrimitives.WriteUInt16BigEndian(_server.GetHoldingRegisterBuffer(OutageUnit)[(UnconfirmedAddress * 2)..], savedValue);
            _server.RequestValidator = (_, function, address, _) =>
            {
                requests.Enqueue((function, address));
                return ModbusExceptionCode.OK;
            };
            _server.EnableRaisingEvents = true;
            _server.AlwaysRaiseChangedEvent = true;
            _server.RegistersChanged += (_, args) =>
            {
                if (!args.Registers.Contains(UnconfirmedAddress))
                    return;
                Interlocked.Increment(ref _appliedWrites);
                if (!stopAfterWrite)
                    return;

                Connections.StopListening();
                if (rtuPort is null)
                    Connections.ShutdownLatestPeer();
                else
                    rtuPort.DisconnectBeforeReply();
            };
            if (tcpServer is not null)
                tcpServer.Start(Connections, leaveOpen: true);
            else
                ((ModbusRtuServer)_server).Start(rtuPort!);
        }

        public LoopbackConnections Connections { get; }
        public int AppliedWrites => Volatile.Read(ref _appliedWrites);
        public ushort SavedValue
        {
            get
            {
                lock (_server.Lock)
                {
                    return BinaryPrimitives.ReadUInt16BigEndian(
                        _server.GetHoldingRegisterBuffer(OutageUnit)[(UnconfirmedAddress * 2)..]);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (Connections)
            using (_server)
                await StopLoopbackServerAsync(_server, Connections);
        }
    }

    private sealed class OutageRetryProbe
    {
        private long _scheduledAt;
        private int _holdNextDial;
        public ConcurrentQueue<(TimeSpan Waited, TimeSpan DialDuration, Exception? Failure)> Attempts { get; } = new();
        public TaskCompletionSource HeldDialStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource HeldDialCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LastDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void HoldNextDial() => Interlocked.Exchange(ref _holdNextDial, 1);

        public ValueTask ConnectSocketAsync(TcpClient client, IPEndPoint endpoint, CancellationToken token) =>
            Interlocked.Exchange(ref _holdNextDial, 0) == 0 ? client.ConnectAsync(endpoint, token) : WaitForCancellationAsync(token);

        private async ValueTask WaitForCancellationAsync(CancellationToken token)
        {
            var pending = Task.Delay(Timeout.InfiniteTimeSpan, token);
            HeldDialStarted.SetResult();
            try
            {
                await pending;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                HeldDialCanceled.SetResult();
                throw;
            }
        }

        public TimeSpan Schedule(int attempt)
        {
            _scheduledAt = Stopwatch.GetTimestamp();
            if (attempt == 2)
                SecondDelay.TrySetResult();
            if (attempt == 3)
                LastDelay.TrySetResult();
            return RetryDelays[attempt - 1];
        }

        public void Connect(RetryModbusTcpClientBase client)
        {
            var started = Stopwatch.GetTimestamp();
            var waited = Stopwatch.GetElapsedTime(_scheduledAt, started);
            try
            {
                client.Connect();
                Attempts.Enqueue((waited, Stopwatch.GetElapsedTime(started), null));
            }
            catch (Exception ex)
            {
                Attempts.Enqueue((waited, Stopwatch.GetElapsedTime(started), ex));
                throw;
            }
        }

        public void AssertAttempts(int expectedCount, bool finalSucceeded, bool expectCanceledDial = false)
        {
            var attempts = Attempts.ToArray();
            Assert.Equal(expectedCount, attempts.Length);
            for (var index = 0; index < attempts.Length; index++)
            {
                var (waited, _, failure) = attempts[index];
                Assert.True(waited >= RetryDelays[index] - TimeSpan.FromMilliseconds(20),
                    $"Before dial {index + 1}, expected {RetryDelays[index].TotalMilliseconds:F0} ms, observed {waited.TotalMilliseconds:F1} ms.");
                if (finalSucceeded && index == attempts.Length - 1)
                    Assert.Null(failure);
                else if (expectCanceledDial)
                    Assert.IsAssignableFrom<OperationCanceledException>(failure);
                else
                    Assert.True(failure is SocketException or TimeoutException, failure?.ToString());
            }
        }

        public string Describe() => string.Join(", ", Attempts.Select((attempt, index) =>
            $"dial {index + 1} after {attempt.Waited.TotalMilliseconds:F1} ms, took {attempt.DialDuration.TotalMilliseconds:F1} ms: " +
            (attempt.Failure is SocketException socket ? socket.SocketErrorCode.ToString() : attempt.Failure?.GetType().Name ?? "connected")));
    }
}
