import os
from pathlib import Path


TESTS = Path("src/Tests/IO/Modbus/SnowyRiver.IO.Modbus.FluentModbus.Tests")


def replace_once(file, before, after):
    source = file.read_text(encoding="utf-8")
    if source.count(before) != 1:
        raise ValueError(f"Cannot identify a unique fault injection point in {file.name}")
    file.write_text(source.replace(before, after), encoding="utf-8", newline="\n")


mode = os.environ["GITHUB_REF_NAME"]
if mode == "codex/windows-trx-assertion-failure":
    verified = '            timeline.Mark("client: unconfirmed write and canceled queued write verified");\n'
    injected = '''            if (!useRtuOverTcp)
            {
                timeline.Mark("fault injection: checking an intentionally wrong client connection state");
                Assert.True(client.IsConnected, "Injected client-state assertion failure after Close returned.");
            }
'''
    replace_once(TESTS / "RetryModbusTcpClientTests.cs", verified, verified + injected)
elif mode == "codex/windows-trx-connection-timeout":
    reply = '''            await recovered.GetStream().WriteAsync(MakeRegisterReply(request, rtuOverTcp, expectedValue), token);
            timeline.Mark("fixture: recovery reply sent");
'''
    withheld = '''            if (!rtuOverTcp && isWrite)
                timeline.Mark("fixture: deliberately withholding the recovery reply");
            else
            {
                await recovered.GetStream().WriteAsync(MakeRegisterReply(request, rtuOverTcp, expectedValue), token);
                timeline.Mark("fixture: recovery reply sent");
            }
'''
    replace_once(TESTS / "LoopbackModbusTcpTests.DelayedDuplicates.cs", reply, withheld)
else:
    raise ValueError(f"Unexpected test fault injection ref {mode}")
print(f"Configured fault injection for {mode}")
