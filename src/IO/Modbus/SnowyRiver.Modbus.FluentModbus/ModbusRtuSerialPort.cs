using FluentModbus;
using SnowyRiver.IO.SerialPort;

namespace SnowyRiver.Modbus.FluentModbus;

public class ModbusRtuSerialPort : SerialPort, IModbusRtuSerialPort
{
    internal (string PortName, long RetryDeadline)? ReopenWindow
    {
        get => RecentClose;
        set => RecentClose = value;
    }

    public ModbusRtuSerialPort(string portName, int baudRate, System.IO.Ports.Parity parity)
        : base(portName, baudRate, parity)
    {
    }

    internal ModbusRtuSerialPort(string portName, SerialPortOptions options)
        : base(portName, options, applySynchronousTimeouts: true)
    {
    }
}
