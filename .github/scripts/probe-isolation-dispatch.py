from importlib.util import module_from_spec, spec_from_file_location
import json
import os
from pathlib import Path
import sys
from threading import Barrier, Event, Lock


CHECKOUT = Path.cwd()
TEMP = Path(os.environ["RUNNER_TEMP"]) / "isolation-dispatch-probe"
TEMP.mkdir()
spec = spec_from_file_location("isolation", CHECKOUT / ".github/scripts/test-isolation.py")
module = module_from_spec(spec)
spec.loader.exec_module(module)

modbus = module.PROJECTS[module.MODBUS_FOLDER]
configuration = module.PROJECTS["Tests/Configuration"]
first_failure = Event()
configuration_busy = Event()
modbus_workers = Barrier(4)
configuration_workers = Barrier(2, action=configuration_busy.set)
activity = Lock()
discoveries = []
started_after_failure = []
completed_reports = []
cases = [{"ID": str(index), "DisplayName": f"case {index}", "Explicit": False} for index in range(12)]
failure_message = "Injected first Modbus isolated-case failure"


class ObservedRun(module.IsolationRun):
    def dispatch(self, check, *args, **kwargs):
        try:
            return super().dispatch(check, *args, **kwargs)
        except module.IsolationStopped:
            first_failure.set()
            raise


def mock_command(command, cwd, environment=None, timeout=60):
    if command[1] == "msbuild":
        project = command[2].stem
        with activity:
            discoveries.append(project)
        executable = TEMP / f"{project}.dll"
        executable.touch()
        return str(executable)
    return json.dumps(cases)


def mock_tests(assembly, report, args=(), environment=None):
    project = assembly.stem
    if args[0] != "-id":
        report.write_text("suite completed\n", encoding="utf-8")
        if "SNOWYRIVER_TEST_WORKING_DIRECTORY_REPORT" in environment:
            Path(environment["SNOWYRIVER_TEST_WORKING_DIRECTORY_REPORT"]).write_text(
                environment["SNOWYRIVER_TEST_WORKING_DIRECTORY"], encoding="utf-8")
        names = [case["DisplayName"] for case in cases]
        return names[::-1] if environment["SNOWYRIVER_TEST_ORDER"] == "reverse" else names

    case = args[1]
    if first_failure.is_set():
        with activity:
            started_after_failure.append((project, case))
    barrier = modbus_workers if project == modbus else configuration_workers
    barrier.wait(8)
    if project == modbus and case == "0":
        if not configuration_busy.wait(8):
            raise RuntimeError("Other project did not start both controlled checks")
        raise RuntimeError(failure_message)

    if not first_failure.wait(8):
        raise RuntimeError("The injected failure did not reach the scheduler")
    report.write_text(f"finished {project} case {case} after failure\n", encoding="utf-8")
    with activity:
        completed_reports.append(report)
    return [cases[int(case)]["DisplayName"]]


module.IsolationRun = ObservedRun
module.run = mock_command
module.run_tests = mock_tests
sys.argv = [str(spec.origin), "--output", str(TEMP / "reports")]
try:
    module.main()
except RuntimeError as error:
    if str(error) != failure_message:
        raise
else:
    raise AssertionError("Isolation unexpectedly succeeded")

assert sorted(discoveries) == sorted([modbus, configuration]), discoveries
assert not started_after_failure, started_after_failure
assert len(completed_reports) == 5 and all(path.is_file() for path in completed_reports), completed_reports
print("ISOLATION_FAULT_VERIFIED no new dispatch, 5 active reports saved, first failure surfaced")
