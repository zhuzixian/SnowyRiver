using FluentModbus;
using Polly.Retry;
using SnowyRiver.IO.SerialPort;

namespace SnowyRiver.Modbus.FluentModbus;

public class RetryModbusRtuClient(
    ModbusRtuClientOptions options, 
    AsyncRetryPolicy retryPolicy,
    ModbusRtuClient modbusClient)
    :RetryModbusClient(options, modbusClient, retryPolicy),
        IModbusRtuClient
{
    private ISerialPort? _serialPort;
    private ModbusRtuSerialPort? _ownedSerialPort;
    private (string PortName, long RetryDeadline)? _lastOwnedPortClose;
    private volatile bool _closed;

    public override bool IsConnected => !_closed && base.IsConnected;

    public override void Connect()
    {
        Connect(options.PortName);
    }

    public void Connect(string port)
    {
        using var connectionLock = AsyncLocker.Lock();
        ThrowIfReconnectCanceled();
        var serialPort = new ModbusRtuSerialPort(port, options);
        try
        {
            InitializePort(serialPort, options.Endian, ownedPort: serialPort);
        }
        finally
        {
            if (!ReferenceEquals(_ownedSerialPort, serialPort))
            {
                DisposeOwnedPort(serialPort);
            }
        }
    }

    public void Connect(ModbusRtuSerialPort port)
    {
        Initialize(port, options.Endian);
    }

    public void Initialize(IModbusRtuSerialPort serialPort, ModbusEndianness endianness)
    {
        ArgumentNullException.ThrowIfNull(serialPort);

        using var connectionLock = AsyncLocker.Lock();
        ThrowIfReconnectCanceled();
        InitializePort(serialPort, endianness);
    }

    public override void Close() => CloseConnection(ClosePort);

    private void InitializePort(IModbusRtuSerialPort serialPort, ModbusEndianness endianness,
        ModbusRtuSerialPort? ownedPort = null)
    {
        if (!serialPort.IsOpen)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (_ownedSerialPort is { } currentPort && !ReferenceEquals(currentPort, serialPort) &&
                string.Equals(currentPort.PortName, serialPort.PortName, comparison))
            {
                // Reopening an owned port requires releasing its existing handle first.
                ClosePort();
            }

            if (ownedPort is not null)
                ownedPort.ReopenWindow = _lastOwnedPortClose;

            // FluentModbus changes its port reference before opening it.
            serialPort.Open();
        }

        try
        {
            modbusClient.Close();
            modbusClient.Initialize(serialPort, endianness);
        }
        catch
        {
            ClosePort();
            throw;
        }

        var previousOwnedPort = _ownedSerialPort;
        _ownedSerialPort = ReferenceEquals(previousOwnedPort, serialPort) ? previousOwnedPort : ownedPort;
        _serialPort = serialPort as ISerialPort;
        _closed = false;
        MarkConnectionOpen();
        if (!ReferenceEquals(previousOwnedPort, _ownedSerialPort))
        {
            DisposeOwnedPort(previousOwnedPort);
        }
    }

    private void ClosePort()
    {
        var ownedPort = _ownedSerialPort;
        _closed = true;
        _serialPort = null;
        _ownedSerialPort = null;

        try
        {
            modbusClient.Close();
        }
        finally
        {
            DisposeOwnedPort(ownedPort);
        }
    }

    private void DisposeOwnedPort(ModbusRtuSerialPort? port)
    {
        if (port is null) return;

        port.Dispose();
        if (port.ReopenWindow is { } closedPort)
            _lastOwnedPortClose = closedPort;
    }


    public Task<TResult> ExecuteAsync<TResult>(Func<ISerialPort?, CancellationToken, Task<TResult>> task, 
        bool isUpdateLastAccessTime = true,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(ct => task(_serialPort, ct), isUpdateLastAccessTime, cancellationToken);
    }

    public Task ExecuteAsync(Func<ISerialPort?, CancellationToken, Task> task, bool isUpdateLastAccessTime = true, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(ct => task(_serialPort, ct), isUpdateLastAccessTime, cancellationToken);
    }

    public void Execute(Action<ISerialPort> action)
    {
        using var connectionLock = AsyncLocker.Lock();
        if (_serialPort is null)
        {
            throw new InvalidOperationException("Serial port is not connected.");
        }

        action(_serialPort);
    }
}
