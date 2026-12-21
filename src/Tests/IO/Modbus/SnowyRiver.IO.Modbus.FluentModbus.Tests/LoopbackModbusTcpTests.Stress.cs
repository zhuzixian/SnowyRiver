using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using FluentModbus;
using Polly;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public partial class LoopbackModbusTcpTests
{
    private const int StressRounds = 32;
    private const byte StressUnit = ModbusReconnectRegression.Unit;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentCloseKeepsRequestsAndRepliesOnTheirOwnConnection(bool rtuOverTcp)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(rtuOverTcp ? 90 : 30));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var replies = new StressReplyGate(token);
        var rtuPort = rtuOverTcp ? new RtuStreamPort(connections) : null;
        using ModbusServer server = rtuOverTcp ? new ModbusRtuServer(StressUnit) : new ModbusTcpServer();
        server.RequestValidator = replies.RecordRequest;
        if (server is ModbusTcpServer tcpServer)
        {
            tcpServer.AddUnit(StressUnit);
            tcpServer.Start(connections, leaveOpen: true);
        }
        else
        {
            ((ModbusRtuServer)server).Start(rtuPort!);
        }

        var options = CreateOptions(connections);
        var policy = Policy.Handle<IOException>().RetryAsync(0);
        using var tcpTransport = rtuOverTcp ? null : new ModbusTcpClient();
        using var rtuTransport = rtuOverTcp ? new ModbusRtuOverTcpClient() : null;
        RetryModbusTcpClientBase client = rtuOverTcp
            ? new RetryModbusRtuOverTcpClient(options, policy, rtuTransport!)
            : new RetryModbusTcpClient(options, policy, tcpTransport!);

        try
        {
            client.Connect();
            var slowestClose = TimeSpan.Zero;
            for (var round = 0; round < StressRounds; round++)
            {
                try
                {
                    var closeTime = await VerifyStressRound(client, connections, server, rtuPort, replies, round, token);
                    if (closeTime > slowestClose)
                        slowestClose = closeTime;
                }
                catch
                {
                    TestContext.Current.TestOutputHelper?.WriteLine(
                        $"Round {round}, sockets={connections.AcceptedCount}, requests={string.Join(", ", replies.Received)}");
                    throw;
                }
            }

            var expectedConnections = StressRounds + 1;
            if (rtuOverTcp)
            {
                // Distinct write echoes can share a connection. Three fresh reads need a replacement
                // in each round, as do interrupted reads after the first round.
                expectedConnections += 3 * StressRounds + StressRounds - StressRounds / 4 - 1;
            }
            Assert.Equal(expectedConnections, connections.AcceptedCount);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{(rtuOverTcp ? "RTU over TCP" : "Modbus TCP")}: rounds={StressRounds}, peer shutdowns={StressRounds / 2}, " +
                $"late replies={StressRounds / 2}, queued operations={StressRounds * 6}, longest close={slowestClose.TotalMilliseconds:F1} ms");
        }
        finally
        {
            client.Close();
            if (server is ModbusTcpServer closingTcpServer)
                await StopStressTcpServerAsync(closingTcpServer, connections);
            else
                server.Stop();
        }
    }

    private static async Task StopStressTcpServerAsync(ModbusTcpServer server, LoopbackConnections connections)
    {
        connections.StopListening();
        var cleanup = Stopwatch.StartNew();
        while (cleanup.Elapsed < TimeSpan.FromSeconds(5))
        {
            // The FluentModbus cleanup worker removes handlers under this lock. Let it
            // drain first because Stop disposes the list without taking the lock itself.
            if (Monitor.TryEnter(server.Lock))
            {
                try
                {
                    if (server.ConnectionCount == 0)
                    {
                        server.Stop();
                        return;
                    }
                }
                finally
                {
                    Monitor.Exit(server.Lock);
                }
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The Modbus TCP stress server still had connection handlers during teardown.");
    }

    private static async Task<TimeSpan> VerifyStressRound(RetryModbusTcpClientBase client,
        LoopbackConnections connections, ModbusServer server, RtuStreamPort? rtuPort,
        StressReplyGate replies, int round, CancellationToken token)
    {
        var address = (ushort)(100 + round * 16);
        var disconnectPeer = round % 2 == 0;
        var interruptWrite = round % 4 == 3;
        const ushort oldValue = 0xDEAD;
        const ushort interruptedWriteValue = 0xBEEF;
        lock (server.Lock)
        {
            BinaryPrimitives.WriteUInt16BigEndian(server.GetHoldingRegisterBuffer(StressUnit)[(address * 2)..], oldValue);
        }

        using var rescue = CancellationTokenSource.CreateLinkedTokenSource(token);
        var blockedReply = replies.HoldNext();
        if (!disconnectPeer)
            rtuPort?.AllowNextLateReply();

        var active = interruptWrite
            ? client.WriteSingleRegisterAsync(StressUnit, address, interruptedWriteValue, rescue.Token)
            : client.ReadHoldingRegistersAsync<ushort>(StressUnit, address, 1, rescue.Token);
        try
        {
            await blockedReply.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
            var queued = new Task[6];
            for (var index = 0; index < queued.Length; index += 2)
            {
                var queuedAddress = address + 1 + index;
                queued[index] = client.WriteSingleRegisterAsync(StressUnit, queuedAddress, oldValue, rescue.Token);
                queued[index + 1] = client.ReadHoldingRegistersAsync<ushort>(StressUnit, queuedAddress + 1, 1, rescue.Token);
            }
            Assert.All(queued, static request => Assert.False(request.IsCompleted));

            if (disconnectPeer)
            {
                if (rtuPort is null)
                    connections.ShutdownLatestPeer();
                else
                    rtuPort.DisconnectBeforeReply();
            }

            var elapsed = Stopwatch.StartNew();
            if (round % 8 < 2)
            {
                await Task.WhenAll(Task.Run(client.Close, token), Task.Run(client.Close, token))
                    .WaitAsync(TimeSpan.FromSeconds(1), token);
            }
            else
            {
                await Task.Run(client.Close, token).WaitAsync(TimeSpan.FromSeconds(1), token);
            }
            elapsed.Stop();
            Assert.False(client.IsConnected);
            client.Connect();

            var fresh = Enumerable.Range(0, 4).Select(async index =>
            {
                var freshAddress = address + 8 + index;
                var expected = (ushort)(0x4100 + round * 4 + index);
                await client.WriteSingleRegisterAsync(StressUnit, freshAddress, expected, rescue.Token);
                Assert.Equal(expected, Assert.Single(
                    await client.ReadHoldingRegistersAsync<ushort>(StressUnit, freshAddress, 1, rescue.Token)));
            }).ToArray();

            // Allow the old handler to generate its response only after a replacement socket exists.
            blockedReply.Resume.TrySetResult();
            await Task.WhenAll(fresh).WaitAsync(TimeSpan.FromSeconds(rtuPort is null ? 2 : 4), token);

            var failure = await Record.ExceptionAsync(() => active.WaitAsync(TimeSpan.FromSeconds(1), token));
            if (interruptWrite)
                Assert.IsType<ModbusWriteOutcomeUnknownException>(failure);
            else if (disconnectPeer)
                Assert.True(failure is OperationCanceledException or IOException or InvalidOperationException, failure?.ToString());
            else
                Assert.IsAssignableFrom<OperationCanceledException>(failure);

            foreach (var old in queued)
            {
                var error = await Record.ExceptionAsync(() => old.WaitAsync(TimeSpan.FromSeconds(1), token));
                if (disconnectPeer)
                    Assert.True(error is OperationCanceledException or IOException or InvalidOperationException, error?.ToString());
                else
                    Assert.IsAssignableFrom<OperationCanceledException>(error);
            }

            var received = replies.Received.ToArray();
            Assert.Equal((interruptWrite ? ModbusFunctionCode.WriteSingleRegister : ModbusFunctionCode.ReadHoldingRegisters,
                address), received[0]);
            var expectedFresh = Enumerable.Range(address + 8, 4).SelectMany(register => new[]
            {
                (ModbusFunctionCode.ReadHoldingRegisters, (ushort)register),
                (ModbusFunctionCode.WriteSingleRegister, (ushort)register)
            });
            Assert.Equal(expectedFresh.OrderBy(item => item),
                received.Skip(1).OrderBy(item => item));
            lock (server.Lock)
            {
                var registers = server.GetHoldingRegisterBuffer(StressUnit);
                Assert.Equal(interruptWrite ? interruptedWriteValue : oldValue,
                    BinaryPrimitives.ReadUInt16BigEndian(registers[(address * 2)..]));
            }
            replies.Received.Clear();
            return elapsed.Elapsed;
        }
        finally
        {
            blockedReply.Resume.TrySetResult();
            rescue.Cancel();
        }
    }

    private sealed class StressReplyGate(CancellationToken token)
    {
        private BlockedReply? _next;
        public ConcurrentQueue<(ModbusFunctionCode Function, ushort Address)> Received { get; } = new();

        public BlockedReply HoldNext()
        {
            var reply = new BlockedReply();
            Volatile.Write(ref _next, reply);
            return reply;
        }

        public ModbusExceptionCode RecordRequest(byte unit, ModbusFunctionCode function, ushort address, ushort quantity)
        {
            Received.Enqueue((function, address));
            if (Interlocked.Exchange(ref _next, null) is { } held)
            {
                held.RequestReceived.SetResult();
                held.Resume.Task.Wait(token);
            }
            return ModbusExceptionCode.OK;
        }

        public sealed class BlockedReply
        {
            public TaskCompletionSource RequestReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
