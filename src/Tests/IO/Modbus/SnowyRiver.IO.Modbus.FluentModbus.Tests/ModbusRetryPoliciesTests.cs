using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public class ModbusRetryPoliciesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledTransportFailureDoesNotStartRetryOrReconnect(bool transportWasClosed)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var transport = new ModbusRtuClient();
        var retries = 0;
        var reconnects = 0;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ =>
        {
            retries++;
            return TimeSpan.Zero;
        }, () => reconnects++);
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { CallbackRetryPolicy = policy };
        Exception transportError = transportWasClosed
            ? new ObjectDisposedException(nameof(transport))
            : new IOException("Simulated transport failure after cancellation.");

        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ExecuteAsync(_ =>
        {
            caller.Cancel();
            return Task.FromException(transportError);
        }, cancellationToken: caller.Token));

        Assert.Equal(caller.Token, cancellation.CancellationToken);
        Assert.Same(transportError, cancellation.InnerException);
        Assert.Equal(0, retries);
        Assert.Equal(0, reconnects);
    }

    [Fact]
    public async Task CancellationDuringRetryDelayCalculationSkipsReconnect()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var transport = new ModbusRtuClient();
        var reconnects = 0;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ =>
        {
            caller.Cancel();
            return TimeSpan.Zero;
        }, () => reconnects++);
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { CallbackRetryPolicy = policy };

        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ExecuteAsync(_ =>
            Task.FromException(new IOException("Simulated transport failure.")), cancellationToken: caller.Token));

        Assert.Equal(caller.Token, cancellation.CancellationToken);
        Assert.Equal(0, reconnects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportFailureWithoutCancellationStillReconnectsAndRetries(bool reconnectFails)
    {
        using var transport = new ModbusRtuClient();
        var reconnects = 0;
        var policy = ModbusRetryPolicies.CreateWithReconnect(1, _ => TimeSpan.Zero, () =>
        {
            reconnects++;
            if (reconnectFails)
            {
                throw new IOException("Simulated reconnect failure.");
            }
        });
        var client = new RetryModbusRtuClient(new ModbusRtuClientOptions(), policy, transport) { CallbackRetryPolicy = policy };
        var attempts = 0;

        await client.ExecuteAsync(_ => ++attempts == 1
            ? Task.FromException(new IOException("Simulated transport failure."))
            : Task.CompletedTask, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, attempts);
        Assert.Equal(1, reconnects);
    }
}
