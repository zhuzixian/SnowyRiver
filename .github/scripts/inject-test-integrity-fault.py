import os
from pathlib import Path


REFLECTION = Path("src/Tests/Reflection/SnowyRiver.Reflection.Tests/ReflectionHelperTests.cs")
OUTAGE = Path("src/Tests/IO/Modbus/SnowyRiver.IO.Modbus.FluentModbus.Tests/LoopbackModbusTcpTests.Outage.cs")


def replace_once(file, old, new):
    source = file.read_text(encoding="utf-8")
    if source.count(old) != 1:
        raise ValueError(f"Cannot identify fault injection point in {file}")
    file.write_text(source.replace(old, new), encoding="utf-8", newline="\n")


mode = os.environ["INTEGRITY_FAULT"]
if mode == "empty":
    replace_once(REFLECTION, "    [Theory]\n", '    [Trait("Category", "Hardware")]\n    [Theory]\n')
elif mode == "missing":
    replace_once(Path("src/SnowyRiver.slnx"), '    <Project Path="Tests/Reflection/SnowyRiver.Reflection.Tests/SnowyRiver.Reflection.Tests.csproj" />\n', "")
elif mode == "partial":
    replace_once(REFLECTION, "    [InlineData(true)]\n", "")
elif mode == "hang":
    marker = "        // The public scanner examines"
    replace_once(REFLECTION, marker, "        Thread.Sleep(Timeout.Infinite);\n" + marker)
elif mode == "dial-refusal":
    replace_once(OUTAGE, "                Attempts.Enqueue((waited, Stopwatch.GetElapsedTime(started), ex));", """                var failure = ex is OperationCanceledException ? new SocketException((int)SocketError.ConnectionRefused) : ex;
                Attempts.Enqueue((waited, Stopwatch.GetElapsedTime(started), failure));""")
else:
    raise ValueError(f"Unknown integrity fault {mode}")
print(f"Injected {mode} fault")
