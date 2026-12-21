using FluentModbus;
using Polly.Retry;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace SnowyRiver.Modbus.FluentModbus;

public class RetryModbusRtuOverTcpClient(
    ModbusTcpClientOptions options, 
    AsyncRetryPolicy retryPolicy,
    ModbusRtuOverTcpClient modbusOverTcpClient)
    : RetryModbusTcpClientBase(options, retryPolicy, modbusOverTcpClient)
{
    private protected override bool NeedsEndOfStreamDetection => true;

    public override void Close()
    {
        CloseTcpClient(modbusOverTcpClient.Disconnect);
    }

    protected override void Connect(IPEndPoint remoteEndpoint, ModbusEndianness endianness)
    {
        ConnectTcpClient(modbusOverTcpClient.ConnectTimeout, remoteEndpoint,
            (modbusOverTcpClient.ReadTimeout, modbusOverTcpClient.WriteTimeout), modbusOverTcpClient.Disconnect,
            tcpClient =>
            {
                modbusOverTcpClient.Initialize(tcpClient, endianness);
                ref var stream = ref GetNetworkStream(modbusOverTcpClient);
                var validator = new ValidatingModbusTcpStream(tcpClient.Client, stream, rtuOverTcp: true);
                stream = validator;
                return validator;
            }, retryPortCollision: OperatingSystem.IsWindows());
    }

    // Match the FluentModbus 5.3.2 stream adapter used for the MBAP transport.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_networkStream")]
    private static extern ref NetworkStream GetNetworkStream(ModbusRtuOverTcpClient client);
}
