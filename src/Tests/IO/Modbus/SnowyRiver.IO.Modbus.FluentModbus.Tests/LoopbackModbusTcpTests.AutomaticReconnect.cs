using System.Collections.Concurrent;
using System.Net.Sockets;
using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public partial class LoopbackModbusTcpTests
{
    private const int AutomaticReconnectRounds = 12;

    [Fact]
    public async Task RtuOverTcpAcceptsWriteAcknowledgmentBeforePeerDisconnects()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        using var transport = new ModbusRtuOverTcpClient();
        RetryModbusRtuOverTcpClient client = null!;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ => TimeSpan.Zero, () => client.Connect());
        client = new RetryModbusRtuOverTcpClient(CreateOptions(connections), policy, transport);
        try
        {
            client.Connect();
            using var peer = await connections.AcceptTcpClientAsync(token);
            var write = client.WriteSingleRegisterAsync(ModbusReconnectRegression.Unit, 100, (ushort)0x1234, token);
            var stream = peer.GetStream();
            var frame = new byte[8];
            await stream.ReadExactlyAsync(frame, token);
            Assert.Equal((byte)ModbusFunctionCode.WriteSingleRegister, frame[1]);
            // A successful RTU single-register write echoes the request.
            await Task.Delay(60, token);
            await stream.WriteAsync(frame, token);
            peer.Client.Shutdown(SocketShutdown.Send);
            await write.WaitAsync(token);
            Assert.Equal(1, connections.AcceptedCount);
        }
        finally
        {
            client.Close();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PeerDisconnectRecoversReadsWithoutReplayingWrites(bool rtuOverTcp, bool loseWriteReply)
    {
        var timeline = new ModbusTestTimeline(rtuOverTcp);
        const byte unit = ModbusReconnectRegression.Unit;
        const ushort faultAddress = 100;
        const ushort freshAddress = 120;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var connections = new LoopbackConnections();
        var rtuPort = rtuOverTcp ? new RtuStreamPort(connections) : null;
        using ModbusServer server = rtuOverTcp ? new ModbusRtuServer(unit) : new ModbusTcpServer();
        var requests = new ConcurrentQueue<(ModbusFunctionCode Function, ushort Address, int Connection)>();
        var disconnectNext = 0;
        var appliedWrites = 0;
        var automaticReconnects = 0;
        void DisconnectPeer()
        {
            if (rtuPort is null)
                connections.ShutdownLatestPeer();
            else
                rtuPort.DisconnectBeforeReply();
        }

        server.RequestValidator = (_, function, address, _) =>
        {
            requests.Enqueue((function, address, connections.AcceptedCount));
            if (!loseWriteReply && function == ModbusFunctionCode.ReadHoldingRegisters &&
                address == faultAddress && Interlocked.Exchange(ref disconnectNext, 0) != 0)
            {
                DisconnectPeer();
            }
            return ModbusExceptionCode.OK;
        };
        server.EnableRaisingEvents = true;
        server.AlwaysRaiseChangedEvent = true;
        server.RegistersChanged += (_, args) =>
        {
            if (!args.Registers.Contains(faultAddress))
                return;
            Interlocked.Increment(ref appliedWrites);
            if (loseWriteReply && Interlocked.Exchange(ref disconnectNext, 0) != 0)
                DisconnectPeer();
        };
        if (server is ModbusTcpServer tcpServer)
        {
            tcpServer.AddUnit(unit);
            tcpServer.Start(connections, leaveOpen: true);
        }
        else
        {
            ((ModbusRtuServer)server).Start(rtuPort!);
        }

        RetryModbusTcpClientBase client = null!;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ => TimeSpan.Zero, () =>
        {
            automaticReconnects++;
            timeline.Mark($"client: automatic reconnect {automaticReconnects} started");
            client.Connect();
            timeline.Mark($"client: automatic reconnect {automaticReconnects} completed");
        });
        using var tcpTransport = rtuOverTcp ? null : new ModbusTcpClient();
        using var rtuTransport = rtuOverTcp ? new ModbusRtuOverTcpClient() : null;
        client = rtuOverTcp
            ? new RetryModbusRtuOverTcpClient(CreateOptions(connections), policy, rtuTransport!)
            : new RetryModbusTcpClient(CreateOptions(connections), policy, tcpTransport!);

        try
        {
            client.Connect();
            await client.WriteSingleRegisterAsync(unit, faultAddress, (ushort)0x1234, token);
            for (var round = 0; round < AutomaticReconnectRounds; round++)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                var refreshBeforeFault = rtuOverTcp && !loseWriteReply && round > 0;
                var oldConnection = connections.AcceptedCount + (refreshBeforeFault ? 1 : 0);
                var writesBefore = Volatile.Read(ref appliedWrites);
                var expected = loseWriteReply ? (ushort)(0x4500 + round) : (ushort)0x1234;
                requests.Clear();
                Volatile.Write(ref disconnectNext, 1);
                timeline.Mark($"fixture: disconnect armed for round {round + 1}");

                if (loseWriteReply)
                {
                    await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() =>
                        client.WriteSingleRegisterAsync(unit, faultAddress, expected, attempt.Token));
                    Assert.Equal(round, automaticReconnects);
                    Assert.Equal((ModbusFunctionCode.WriteSingleRegister, faultAddress, oldConnection),
                        Assert.Single(requests));
                }

                Assert.Equal(expected, Assert.Single(
                    await client.ReadHoldingRegistersAsync<ushort>(unit, faultAddress, 1, attempt.Token)));
                timeline.Mark($"client: recovery read completed in round {round + 1}");
                Assert.Equal(oldConnection + 1, connections.AcceptedCount);
                Assert.Equal(round + 1, automaticReconnects);
                Assert.Equal(writesBefore + (loseWriteReply ? 1 : 0), Volatile.Read(ref appliedWrites));
                Assert.Equal(
                    new[]
                    {
                        (loseWriteReply ? ModbusFunctionCode.WriteSingleRegister : ModbusFunctionCode.ReadHoldingRegisters,
                            faultAddress, oldConnection),
                        (ModbusFunctionCode.ReadHoldingRegisters, faultAddress, oldConnection + 1)
                    },
                    requests.ToArray());

                ushort[] values = [(ushort)(0x7600 + round), (ushort)(0x9800 + round)];
                await client.WriteMultipleRegistersAsync(unit, freshAddress, values, attempt.Token);
                Assert.Equal(values, await client.ReadHoldingRegistersAsync<ushort>(unit, freshAddress, 2, attempt.Token));
                Assert.Equal(oldConnection + (rtuOverTcp ? 2 : 1), connections.AcceptedCount);
            }

            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{(rtuOverTcp ? "RTU over TCP" : "Modbus TCP")}, lost {(loseWriteReply ? "write" : "read")} reply: " +
                $"rounds={AutomaticReconnectRounds}, auto reconnects={automaticReconnects}, applied writes={appliedWrites}");
        }
        finally
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"sockets={connections.AcceptedCount}, auto reconnects={automaticReconnects}, frames={string.Join(", ", requests)}");
            client.Close();
            await StopLoopbackServerAsync(server, connections);
        }
    }
}
