import argparse
import concurrent.futures
import json
import os
import subprocess
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path
from threading import Lock
from time import perf_counter

MODBUS_FOLDER = "Tests/IO/Modbus"
PROJECTS = {
    "Tests/Configuration": "SnowyRiver.Configuration.Tests",
    "Tests/LocalStorage": "SnowyRiver.LocalStorage.Tests",
    "Tests/EF": "SnowyRiver.EF.DataAccess.Tests",
    MODBUS_FOLDER: "SnowyRiver.IO.Modbus.FluentModbus.Tests",
    "Tests/DDD": "SnowyRiver.Domain.Shared.Tests",
    "Tests/Reflection": "SnowyRiver.Reflection.Tests",
    "Tests/OpenCv": "SnowyRiver.OpenCvSharp.Extensions.Tests",
    # BlinkAnimation has one case. Run its suite to exercise a genuinely different order.
    "Demo/WPF/SnowyRiver.Demo.WPF/Tests": "SnowyRiver.Demo.WPF.Modules.ModuleName.Tests",
}
XUNIT_ARGS = ("-noLogo", "-noColor", "-noAutoReporters", "-preEnumerateTheories", "-trait-", "Category=Hardware")


class IsolationStopped(Exception):
    """An earlier check failed, so this check did not start."""


class IsolationRun:
    def __init__(self):
        self._lock = Lock()
        self._failure = None

    def dispatch(self, check, *args, **kwargs):
        with self._lock:
            if self._failure is not None:
                raise IsolationStopped()

        try:
            return check(*args, **kwargs)
        except IsolationStopped:
            raise
        except Exception as error:
            with self._lock:
                if self._failure is None:
                    self._failure = error
            raise IsolationStopped() from None

    def raise_failure(self):
        if self._failure is not None:
            raise self._failure from None


def run(command, cwd, environment=None, timeout=60):
    result = subprocess.run(command, cwd=cwd, env=environment, timeout=timeout,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8", errors="replace")
    if result.returncode:
        raise RuntimeError(f"{' '.join(map(str, command))} exited {result.returncode}\n{result.stdout}")
    return result.stdout


def run_tests(assembly, report, args=(), environment=None):
    output = run(["dotnet", assembly, *XUNIT_ARGS, *args, "-result-xml", report],
                 cwd=assembly.parent, environment=environment, timeout=240)
    root = ET.parse(report).getroot()
    errors = root.findall(".//errors/error")
    tests = list(root.iter("test"))
    if errors or not tests or any(test.attrib["result"] != "Pass" for test in tests):
        raise RuntimeError(f"Expected a passing run in {report}\n{output}")

    # This runner groups XML by collection. The start time records the actual execution order.
    tests.sort(key=lambda test: test.attrib["start-rtf"])
    return [test.attrib["name"] for test in tests]


def check_project(project_file, output, configuration, artifacts_path, case_workers, checks):
    properties = [f"-p:Configuration={configuration}"]
    if artifacts_path:
        properties.append(f"-p:ArtifactsPath={artifacts_path}")
    target = checks.dispatch(run, ["dotnet", "msbuild", project_file, *properties, "-getProperty:TargetPath"],
                             cwd=project_file.parent)
    assembly = Path(target.strip())
    if not assembly.is_file():
        raise RuntimeError(f"Build the solution before running isolation tests. Missing: {assembly}")

    output.mkdir()
    listing = checks.dispatch(run, ["dotnet", assembly, *XUNIT_ARGS, "-list", "full/json"], cwd=assembly.parent)
    (output / "discovery.json").write_text(listing, encoding="utf-8")
    cases = [case for case in json.loads(listing) if not case["Explicit"]]
    if len(cases) < 2:
        raise RuntimeError(f"{project_file.stem} discovery returned fewer than two non-hardware cases.")

    expected = Counter(case["DisplayName"] for case in cases)
    serial = ("-parallelMode", "none")
    environment = dict(os.environ, SNOWYRIVER_TEST_ORDER="forward")
    empty = output / "empty-working-directory"
    empty.mkdir()
    directory_report = output / "working-directory.txt"
    empty_environment = dict(environment, SNOWYRIVER_TEST_WORKING_DIRECTORY=str(empty),
                             SNOWYRIVER_TEST_WORKING_DIRECTORY_REPORT=str(directory_report))
    scenarios = {
        "forward": environment,
        "reverse": dict(environment, SNOWYRIVER_TEST_ORDER="reverse"),
        "empty-directory": empty_environment,
    }

    def check_scenario(item):
        name, scenario_environment = item
        started = perf_counter()
        results = run_tests(assembly, output / f"{name}.xml", serial, scenario_environment)
        print(f"{project_file.stem} {name}: {perf_counter() - started:.1f}s", flush=True)
        return results

    # Modbus spends most of this step waiting on loopback I/O. Each scenario still runs
    # its entire ordered suite serially, in a separate process with its own listeners.
    suite_workers = 3 if project_file.stem == PROJECTS[MODBUS_FOLDER] else 1
    started = perf_counter()
    with concurrent.futures.ThreadPoolExecutor(max_workers=suite_workers) as executor:
        forward, reverse, empty_results = executor.map(lambda item: checks.dispatch(check_scenario, item), scenarios.items())
    suite_seconds = perf_counter() - started

    if Counter(forward) != expected or Counter(reverse) != expected or reverse != forward[::-1]:
        raise RuntimeError(f"{project_file.stem} did not run the same cases in opposite orders. See {output}.")
    if (not directory_report.is_file() or Path(directory_report.read_text(encoding="utf-8")).resolve() != empty
            or empty_results != forward):
        raise RuntimeError(f"{project_file.stem} did not reproduce the forward run in {empty}. See {output}.")
    leftovers = sorted(path.name for path in empty.iterdir())
    if leftovers:
        raise RuntimeError(f"{project_file.stem} left files in the test working directory: {leftovers}.")

    def check_case(case):
        result = run_tests(assembly, output / f"{case['ID']}.xml", ("-id", case["ID"]))
        if result != [case["DisplayName"]]:
            raise RuntimeError(f"Expected exactly {case['DisplayName']} from an isolated run, got {result}.")

    started = perf_counter()
    with concurrent.futures.ThreadPoolExecutor(max_workers=case_workers) as executor:
        for _ in executor.map(lambda case: checks.dispatch(check_case, case), cases):
            pass

    print(f"{project_file.stem}: {len(cases)} cases passed alone, in both suite orders and in an empty directory.",
          flush=True)
    print(f"{project_file.stem}: ordered suites {suite_seconds:.1f}s wall, "
          f"individual cases {perf_counter() - started:.1f}s wall.", flush=True)
    return len(cases)


def main():
    parser = argparse.ArgumentParser(description="Compare the Windows test isolation runs.")
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--artifacts-path", type=Path)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True)
    artifacts = args.artifacts_path.resolve() if args.artifacts_path is not None else None

    source = Path(__file__).resolve().parents[2] / "src"
    checks = IsolationRun()

    def check(folder, case_workers):
        name = PROJECTS[folder]
        return checks.dispatch(check_project, source / folder / name / f"{name}.csproj", output / name,
                               args.configuration, artifacts, case_workers, checks)

    # Overlap Modbus loopback waits with one other project. The two groups run at most
    # six test processes combined, and each ordered suite still runs cases serially.
    try:
        with concurrent.futures.ThreadPoolExecutor(max_workers=1) as executor:
            modbus = executor.submit(check, MODBUS_FOLDER, 4)
            total = sum(check(folder, 2) for folder in PROJECTS if folder != MODBUS_FOLDER)
            total += modbus.result()
    except IsolationStopped:
        # Running children can finish writing their reports before surfacing the first failure.
        checks.raise_failure()
        raise
    print(f"Verified {total} non-hardware cases across {len(PROJECTS)} test projects.", flush=True)


if __name__ == "__main__":
    main()
