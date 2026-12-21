using System.Diagnostics;

namespace SnowyRiver.IO.Modbus.FluentModbus.Tests;

internal sealed class ModbusTestTimeline(bool rtuOverTcp)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly ITestOutputHelper? _output = TestContext.Current.TestOutputHelper;
    private readonly string _protocol = rtuOverTcp ? "Modbus RTU over TCP" : "Modbus TCP";

    public void Mark(string stage) =>
        _output?.WriteLine(FormattableString.Invariant($"{_protocol} +{Stopwatch.GetElapsedTime(_started).TotalMilliseconds:F1} ms {stage}"));
}
