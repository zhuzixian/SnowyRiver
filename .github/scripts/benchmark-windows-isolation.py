from hashlib import sha256
import json
import os
from pathlib import Path
import subprocess
import sys
from time import perf_counter
from unittest.mock import patch
import xml.etree.ElementTree as ET


SCRIPT = Path(__file__).with_name("test-isolation.py").resolve()
BASELINE = "6693db81f33399d75f3b9746655b9e4a21491e6f"
MODBUS = "SnowyRiver.IO.Modbus.FluentModbus.Tests"


def assemblies():
    paths = subprocess.check_output(["git", "ls-files", "src/*Tests.csproj"], text=True).splitlines()
    fingerprints = {}
    for path in map(Path, paths):
        candidates = list((path.parent / "bin" / "Release").rglob(f"{path.stem}.dll"))
        assert len(candidates) == 1, (path, candidates)
        fingerprints[path.stem] = sha256(candidates[0].read_bytes()).hexdigest()
    assert len(fingerprints) == 14, fingerprints.keys()
    return fingerprints


def isolation_signature(output):
    projects = {}
    for directory in sorted(output.iterdir()):
        cases = {
            case["ID"]: case["DisplayName"]
            for case in json.loads((directory / "discovery.json").read_text(encoding="utf-8"))
            if not case["Explicit"]
        }
        reports = {}
        for report in directory.glob("*.xml"):
            root = ET.parse(report).getroot()
            assert not root.findall(".//errors/error"), report
            tests = sorted(root.iter("test"), key=lambda test: test.attrib["start-rtf"])
            assert all(test.attrib["result"] == "Pass" for test in tests), report
            reports[report.stem] = [test.attrib["name"] for test in tests]
        assert set(reports) == set(cases) | {"forward", "reverse", "empty-directory"}, directory
        for case, name in cases.items():
            assert reports[case] == [name], (directory, case)
        assert reports["reverse"] == reports["forward"][::-1], directory
        assert reports["empty-directory"] == reports["forward"], directory
        assert (directory / "working-directory.txt").read_text(encoding="utf-8").strip(), directory
        assert not any((directory / "empty-working-directory").iterdir()), directory
        projects[directory.name] = {"cases": cases, "reports": reports}
    assert len(projects) == 8 and sum(len(project["cases"]) for project in projects.values()) == 384, projects.keys()
    return projects


def run_round(source, output, mode):
    module = {"__name__": "isolation_benchmark", "__file__": str(SCRIPT)}
    exec(compile(source, str(SCRIPT), "exec"), module)
    original = module["check_project"]
    intervals = {}

    def timed(project, *args, **kwargs):
        start = perf_counter()
        try:
            return original(project, *args, **kwargs)
        finally:
            intervals[project.stem] = (start, perf_counter())

    module["check_project"] = timed
    start = perf_counter()
    with patch.object(sys, "argv", [str(SCRIPT), "--output", str(output)]):
        module["main"]()
    seconds = perf_counter() - start

    modbus_start, modbus_end = intervals[MODBUS]
    overlap = sum(
        max(0.0, min(end, modbus_end) - max(begin, modbus_start))
        for project, (begin, end) in intervals.items()
        if project != MODBUS
    )
    assert (overlap > 0) == (mode == "parallel"), (mode, intervals)
    return {"mode": mode, "seconds": round(seconds, 2), "overlap": round(overlap, 2)}


def main():
    base = subprocess.check_output(["git", "show", f"{BASELINE}:.github/scripts/test-isolation.py"])
    candidate = SCRIPT.read_bytes()
    root = Path(os.environ["RUNNER_TEMP"]) / "isolation-benchmark"
    root.mkdir()
    builds = assemblies()
    expected = None
    results = []
    for index, mode in enumerate(os.environ["ORDER"].split(","), start=1):
        output = root / f"{index}-{mode}"
        print(f"Starting round {index}: {mode}", flush=True)
        row = run_round(base if mode == "serial" else candidate, output, mode)
        signature = isolation_signature(output)
        if expected is None:
            expected = signature
        assert signature == expected, f"Round {index} produced different case IDs, outcomes or execution orders"
        assert assemblies() == builds, f"Build outputs changed during round {index}"
        print("ISOLATION_BENCHMARK_ROUND " + json.dumps(row), flush=True)
        results.append(row)
    (root / "evidence.json").write_text(json.dumps({"assemblies": builds, "rounds": results}, indent=2), encoding="utf-8")
    print("ISOLATION_BENCHMARK_RESULTS " + json.dumps(results), flush=True)


if __name__ == "__main__":
    main()
