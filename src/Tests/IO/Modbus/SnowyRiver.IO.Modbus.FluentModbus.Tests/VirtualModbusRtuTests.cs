using System.IO.Ports;
using FluentModbus;
using SnowyRiver.Modbus.FluentModbus;
using ModbusRtuSerialPort = SnowyRiver.Modbus.FluentModbus.ModbusRtuSerialPort;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

public class VirtualModbusRtuTests
{
    private const int BaudRate = 115200;

    [Fact]
    [Trait("Category", "Hardware")]
    public async Task Com3ReconnectDoesNotReplayEarlierRtuRequests()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var serverPort = new ModbusRtuSerialPort("COM4", BaudRate, Parity.None)
        {
            ReadTimeout = ModbusRtuSerialPort.InfiniteTimeout,
            WriteTimeout = 1000
        };
        var replies = new RtuReplyGate(serverPort);
        using var server = new ModbusRtuServer(ModbusReconnectRegression.Unit);
        using var transport = new ModbusRtuClient();

        server.Start(replies);
        try
        {
            await ModbusReconnectRegression.VerifyAsync(server, policy =>
                new RetryModbusRtuClient(new ModbusRtuClientOptions
                {
                    PortName = "COM3",
                    BaudRate = BaudRate,
                    Parity = Parity.None,
                    Endian = ModbusEndianness.BigEndian,
                    ReadTimeout = 400,
                    WriteTimeout = 1000
                }, policy, transport) { WriteRetryPolicy = policy },
                replies.DropNextReply, token, connectionIdentity: client =>
                {
                    object? connection = null;
                    ((RetryModbusRtuClient)client).Execute(port => connection = port);
                    return connection;
                });
        }
        finally
        {
            server.Stop();
        }
    }

    private sealed class RtuReplyGate(ModbusRtuSerialPort port) : IModbusRtuSerialPort
    {
        private int _dropNextReply;

        public void DropNextReply() => Interlocked.Exchange(ref _dropNextReply, 1);

        public string PortName => port.PortName;
        public bool IsOpen => port.IsOpen;
        public void Open() => port.Open();
        public void Close() => port.Close();
        public int Read(byte[] buffer, int offset, int count) => port.Read(buffer, offset, count);
        public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            port.ReadAsync(buffer, offset, count, token);

        public void Write(byte[] buffer, int offset, int count)
        {
            if (Interlocked.Exchange(ref _dropNextReply, 0) == 0)
                port.Write(buffer, offset, count);
        }

        public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            Interlocked.Exchange(ref _dropNextReply, 0) == 0
                ? port.WriteAsync(buffer, offset, count, token)
                : Task.CompletedTask;
    }
}
