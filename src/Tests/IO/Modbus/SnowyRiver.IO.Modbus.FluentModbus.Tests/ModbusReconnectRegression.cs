using System.Buffers.Binary;
using System.Collections.Concurrent;
using FluentModbus;
using Polly.Retry;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

internal static class ModbusReconnectRegression
{
    public const byte Unit = 1;
    public static int StageCount => Enum.GetValues<RetryStage>().Length;

    public static async Task VerifyAsync(ModbusServer server, Func<AsyncRetryPolicy, RetryModbusClient> createClient,
        Action deferNextReply, CancellationToken token, Action? releaseReply = null,
        Func<RetryModbusClient, object?>? connectionIdentity = null)
    {
        var received = new ConcurrentQueue<(ModbusFunctionCode Function, ushort Address, ushort Quantity)>();
        var validateRequest = server.RequestValidator;
        server.RequestValidator = (unit, function, address, quantity) =>
        {
            received.Enqueue((function, address, quantity));
            return validateRequest?.Invoke(unit, function, address, quantity) ?? ModbusExceptionCode.OK;
        };

        RetryProbe probe = null!;
        RetryModbusClient client = null!;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ => probe.GetDelay(), () => probe.Reconnect(client));
        client = createClient(policy);

        foreach (var stage in Enum.GetValues<RetryStage>())
        {
            probe = new RetryProbe(stage, token, client is RetryModbusTcpClientBase);
            received.Clear();
            try
            {
                await VerifyReconnect(server, deferNextReply, received, client, probe, token, releaseReply, connectionIdentity);
            }
            finally
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"{stage}: received {string.Join(", ", received.Select(frame => $"{frame.Function}@{frame.Address}x{frame.Quantity}"))}");
            }
        }
    }

    private static async Task VerifyReconnect(ModbusServer server, Action deferNextReply,
        ConcurrentQueue<(ModbusFunctionCode Function, ushort Address, ushort Quantity)> received,
        RetryModbusClient client, RetryProbe probe, CancellationToken token,
        Action? releaseReply, Func<RetryModbusClient, object?>? connectionIdentity)
    {
        const ushort retryAddress = 10;
        const ushort queuedWriteAddress = 20;
        const ushort queuedReadAddress = 21;
        const ushort disconnectedWriteAddress = 22;
        const ushort newWriteAddress = 30;
        const ushort newMultipleAddress = 31;
        const ushort firstValue = 0x1234;
        const ushort secondValue = 0x4567;
        const ushort thirdValue = 0x89AB;

        var stage = probe.Stage;
        using var retryLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            client.Connect();
            deferNextReply();
            var retryFunction = stage == RetryStage.InReconnect
                ? ModbusFunctionCode.WriteSingleRegister : ModbusFunctionCode.ReadHoldingRegisters;
            var retrying = stage == RetryStage.InReconnect
                ? client.WriteSingleRegisterAsync(Unit, retryAddress, firstValue, retryLifetime.Token)
                : client.ReadHoldingRegistersAsync<ushort>(Unit, retryAddress, 1, retryLifetime.Token);

            await probe.Reached.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.Equal((retryFunction, retryAddress, (ushort)1), Assert.Single(received));
            var queuedWrite = client.WriteSingleRegisterAsync(Unit, queuedWriteAddress, secondValue, token);
            var queuedRead = client.ReadHoldingRegistersAsync<ushort>(Unit, queuedReadAddress, 1, token);
            Assert.False(retrying.IsCompleted);
            Assert.False(queuedWrite.IsCompleted);
            Assert.False(queuedRead.IsCompleted);

            try
            {
                client.Close();
                Assert.False(client.IsConnected);
                var whileDisconnected = stage == RetryStage.RetryDelay ? null :
                    client.WriteSingleRegisterAsync(Unit, disconnectedWriteAddress, thirdValue, token);
                if (whileDisconnected is not null)
                    Assert.False(whileDisconnected.IsCompleted);

                client.Connect();
                Assert.True(client.IsConnected);
                var reopenedConnection = connectionIdentity?.Invoke(client);
                releaseReply?.Invoke();
                var freshWrite = client.WriteSingleRegisterAsync(Unit, newWriteAddress, firstValue, token);
                if (stage != RetryStage.RetryDelay)
                    Assert.False(freshWrite.IsCompleted);
                if (whileDisconnected is not null)
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => whileDisconnected.WaitAsync(TimeSpan.FromSeconds(1), token));
                probe.Resume.TrySetResult();

                if (retryFunction == ModbusFunctionCode.WriteSingleRegister)
                    await Assert.ThrowsAsync<ModbusWriteOutcomeUnknownException>(() => retrying.WaitAsync(token));
                else
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retrying.WaitAsync(token));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedWrite.WaitAsync(token));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedRead.WaitAsync(token));
                await freshWrite.WaitAsync(token);
                if (connectionIdentity is not null)
                    Assert.Same(reopenedConnection, connectionIdentity(client));
            }
            finally
            {
                probe.Resume.TrySetResult();
            }

            await client.WriteMultipleRegistersAsync(Unit, newMultipleAddress, new[] { secondValue, thirdValue }, token);
            Assert.Equal(new[] { firstValue, secondValue, thirdValue },
                await client.ReadHoldingRegistersAsync<ushort>(Unit, newWriteAddress, 3, token));
            lock (server.Lock)
            {
                var registers = server.GetHoldingRegisterBuffer(Unit);
                Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16BigEndian(registers[(queuedWriteAddress * 2)..]));
                Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16BigEndian(registers[(disconnectedWriteAddress * 2)..]));
                Assert.Equal(firstValue, BinaryPrimitives.ReadUInt16BigEndian(registers[(newWriteAddress * 2)..]));
                if (retryFunction == ModbusFunctionCode.WriteSingleRegister)
                    Assert.Equal(firstValue, BinaryPrimitives.ReadUInt16BigEndian(registers[(retryAddress * 2)..]));
            }

            Assert.Equal(probe.ExpectedReconnectCalls, probe.ReconnectCalls);
            (ModbusFunctionCode Function, ushort Address, ushort Quantity)[] expected =
            [
                (retryFunction, retryAddress, 1),
                (ModbusFunctionCode.WriteSingleRegister, newWriteAddress, 1),
                (ModbusFunctionCode.WriteMultipleRegisters, newMultipleAddress, 2),
                (ModbusFunctionCode.ReadHoldingRegisters, newWriteAddress, 3)
            ];
            Assert.Equal(expected, received.ToArray());
        }
        finally
        {
            retryLifetime.Cancel();
            probe.Resume.TrySetResult();
            releaseReply?.Invoke();
            client.Close();
        }
    }

    private enum RetryStage
    {
        BeforeReconnect,
        InReconnect,
        RetryDelay
    }

    private sealed class RetryProbe(RetryStage stage, CancellationToken token, bool reconnectAfterDelay)
    {
        private int _reconnectCalls;

        public RetryStage Stage => stage;
        public int ReconnectCalls => Volatile.Read(ref _reconnectCalls);
        public int ExpectedReconnectCalls =>
            stage == RetryStage.BeforeReconnect || (stage == RetryStage.RetryDelay && reconnectAfterDelay) ? 0 : 1;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan GetDelay()
        {
            if (stage == RetryStage.BeforeReconnect)
                Pause();
            if (stage == RetryStage.RetryDelay)
            {
                if (reconnectAfterDelay)
                    Reached.TrySetResult();
                return TimeSpan.FromSeconds(30);
            }
            return TimeSpan.Zero;
        }

        public void Reconnect(RetryModbusClient client)
        {
            Interlocked.Increment(ref _reconnectCalls);
            if (stage == RetryStage.InReconnect)
                Pause();
            if (stage == RetryStage.RetryDelay)
                Reached.TrySetResult();
            else
                client.Connect();
        }

        private void Pause()
        {
            Reached.TrySetResult();
            Resume.Task.Wait(token);
        }
    }

}
