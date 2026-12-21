namespace SnowyRiver.Modbus.FluentModbus;

/// <summary>A transport failure prevented confirmation of whether the device accepted a write.</summary>
public sealed class ModbusWriteOutcomeUnknownException(Exception innerException)
    : IOException("The Modbus write outcome is unknown. Confirm the device state before retrying.", innerException);
