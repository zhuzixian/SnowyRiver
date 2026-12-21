using FluentModbus;
using Polly.Retry;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace SnowyRiver.Modbus.FluentModbus;

public class RetryModbusTcpClient(
    ModbusTcpClientOptions options, 
    AsyncRetryPolicy retryPolicy,
    ModbusTcpClient modbusClient)
    : RetryModbusTcpClientBase(options, retryPolicy, modbusClient),IModbusTcpClient
{
    protected override void Connect(IPEndPoint remoteEndpoint, ModbusEndianness endianness)
    {
        ConnectTcpClient(modbusClient.ConnectTimeout, remoteEndpoint,
            (modbusClient.ReadTimeout, modbusClient.WriteTimeout), modbusClient.Disconnect,
            tcpClient =>
            {
                modbusClient.Initialize(tcpClient, endianness);
                ref var stream = ref GetNetworkStream(modbusClient);
                var validator = new ValidatingModbusTcpStream(tcpClient.Client, stream);
                stream = validator;
                return validator;
            });
    }

    // FluentModbus 5.3.2 initializes from TcpClient and does not expose a stream hook.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_networkStream")]
    private static extern ref NetworkStream GetNetworkStream(ModbusTcpClient client);

    public override void Close()
    {
        CloseTcpClient(modbusClient.Disconnect);
    }
}
