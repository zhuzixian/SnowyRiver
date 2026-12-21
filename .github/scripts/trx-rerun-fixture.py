import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET


SOURCE = Path.cwd()
SNAPSHOT = Path(os.environ["RUNNER_TEMP"]) / "prior-trx"
PREFIX = os.environ["REGRESSION_TRX_PREFIX"]
ATTEMPT = int(os.environ["GITHUB_RUN_ATTEMPT"])
PRIOR_PREFIX = f"non-hardware-{os.environ['GITHUB_RUN_ID']}-1"
MODE = os.environ["GITHUB_HEAD_REF"].removeprefix("codex/trx-rerun-")
PROJECT = "SnowyRiver.Reflection.Tests"


def reports(root, prefix):
    return sorted(root.glob(f"**/TestResults/{prefix}_*.trx"))


def reflection_report(files):
    selected = [file for file in files if file.parent.parent.name == PROJECT]
    if len(selected) != 1:
        raise ValueError(f"Expected exactly one {PROJECT} report")
    return selected[0]


def show_snapshot(files):
    reflection = reflection_report(files)
    counters = ET.parse(reflection).find("./{*}ResultSummary/{*}Counters")
    if counters is None or tuple(counters.attrib[name] for name in ("total", "executed", "passed")) != ("2", "2", "2"):
        raise ValueError("Expected a valid passing report in the prior attempt")
    print(f"PRIOR_TRX_SNAPSHOT {len(files)} reports, reflection SHA-256 {hashlib.sha256(reflection.read_bytes()).hexdigest()}")


def prepare_fault():
    if ATTEMPT != 1 or MODE not in {"hang", "under-run", "missing", "corrupt", "duplicate"}:
        raise ValueError("Unexpected fixture revision or attempt")
    if MODE in {"hang", "under-run"}:
        file = SOURCE / "Tests/AsyncEx/SnowyRiver.AsyncEx.Tests/ExecutorTests.cs"
        content = file.read_text(encoding="utf-8")
        method = "    public async Task WaitForConditionAsync_ReturnsWhenALaterCheckMatches()"
        if MODE == "hang":
            anchor = method + "\n    {\n"
            replacement = anchor + "        await Task.Delay(Timeout.InfiniteTimeSpan);\n"
        else:
            anchor = "    [Fact]\n" + method
            replacement = '    [Fact]\n    [Trait("Category", "Hardware")]\n' + method
        if content.count(anchor) != 1:
            raise ValueError("The selected fixture test was not found exactly once")
        file.write_text(content.replace(anchor, replacement), encoding="utf-8", newline="\n")
    print(f"TRX_RERUN_FAULT {MODE} on attempt {ATTEMPT}")


def retain_and_damage():
    if ATTEMPT != 1:
        raise ValueError("Report faults belong to the first attempt")
    files = reports(SOURCE, PREFIX)
    if len(files) != 14:
        raise ValueError(f"Expected 14 prior-attempt reports before injecting file faults, got {len(files)}")
    for file in files:
        saved = SNAPSHOT / file.relative_to(SOURCE)
        saved.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(file, saved)
    show_snapshot(reports(SNAPSHOT, PRIOR_PREFIX))
    report = reflection_report(files)
    if MODE == "missing":
        report.unlink()
    elif MODE == "corrupt":
        report.write_text("<TestRun>", encoding="utf-8")
    elif MODE == "duplicate":
        shutil.copyfile(report, report.with_name(f"{PREFIX}_duplicate.trx"))


def restore_prior_reports():
    if ATTEMPT != 2:
        raise ValueError("Expected the first full workflow rerun")
    files = reports(SNAPSHOT, PRIOR_PREFIX)
    if len(files) != 14:
        raise ValueError("Expected all 14 authentic reports from attempt 1")
    for saved in files:
        report = SOURCE / saved.relative_to(SNAPSHOT)
        report.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(saved, report)
    show_snapshot(reports(SOURCE, PRIOR_PREFIX))


def prove_prior_report_cannot_fill_current_hole():
    previous = reflection_report(reports(SOURCE, PRIOR_PREFIX))
    show_snapshot(reports(SOURCE, PRIOR_PREFIX))
    current = reflection_report(reports(SOURCE, PREFIX))
    parked = current.with_suffix(".held")
    if previous == current or parked.exists():
        raise ValueError("Cannot stage the verification probe")
    current.rename(parked)
    try:
        check = subprocess.run([sys.executable, "-B", "../.github/scripts/verify-regression-results.py", ".", PREFIX],
                               capture_output=True, text=True, timeout=25)
        print(check.stderr, end="")
        if check.returncode != 1 or f"Missing regression reports for {PROJECT}" not in check.stderr:
            raise ValueError("Verification accepted an old report in place of the missing current report")
    finally:
        parked.rename(current)
    print("STALE_TRX_REJECTED authentic attempt-1 passing report could not replace the attempt-2 report")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=("prepare", "retain", "restore", "prove"))
    command = parser.parse_args().command
    {"prepare": prepare_fault, "retain": retain_and_damage, "restore": restore_prior_reports,
     "prove": prove_prior_report_cannot_fill_current_hole}[command]()
