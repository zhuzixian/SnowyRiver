import argparse
from pathlib import Path, PureWindowsPath
import re
import xml.etree.ElementTree as ET


# Update the affected project when intentionally adding or removing non-hardware cases.
EXPECTED_TESTS = {
    "SnowyRiver.Accounts.Tests": 129,
    "SnowyRiver.AsyncEx.Tests": 11,
    "SnowyRiver.ComponentModel.Tests": 64,
    "SnowyRiver.Configuration.Tests": 30,
    "SnowyRiver.Demo.WPF.Modules.ModuleName.Tests": 39,
    "SnowyRiver.Documents.Converter.Tests": 69,
    "SnowyRiver.Documents.Xps.Tests": 5,
    "SnowyRiver.Domain.Shared.Tests": 6,
    "SnowyRiver.EF.DataAccess.Tests": 33,
    "SnowyRiver.IO.Modbus.FluentModbus.Tests": 220,
    "SnowyRiver.IO.SerialPort.Tests": 58,
    "SnowyRiver.LocalStorage.Tests": 43,
    "SnowyRiver.OpenCvSharp.Extensions.Tests": 11,
    "SnowyRiver.Reflection.Tests": 2,
}


def verify_reports(source, prefix):
    if not re.fullmatch(r"non-hardware-[0-9]+-[0-9]+", prefix):
        raise ValueError(f"Invalid regression report prefix: {prefix}")
    reports = {}
    for report in sorted(source.glob(f"**/TestResults/{prefix}_*.trx")):
        project = report.parent.parent.name
        if project not in EXPECTED_TESTS:
            raise ValueError(f"Unexpected test project report: {report}")
        if project in reports:
            raise ValueError(f"More than one report for {project}: {reports[project]} and {report}")
        reports[project] = report

    missing = EXPECTED_TESTS.keys() - reports.keys()
    if missing:
        raise ValueError(f"Missing regression reports for {', '.join(sorted(missing))}")

    for project, expected in EXPECTED_TESTS.items():
        report = reports[project]
        try:
            root = ET.parse(report).getroot()
        except ET.ParseError as error:
            raise ValueError(f"Invalid regression report {report}: {error}") from error
        assemblies = {PureWindowsPath(test.attrib["storage"]).stem.casefold()
                      for test in root.findall("./{*}TestDefinitions/{*}UnitTest")}
        summary = root.find("./{*}ResultSummary")
        counters = summary.find("./{*}Counters") if summary is not None else None
        if counters is None:
            raise ValueError(f"Missing counters for {project}")
        if assemblies != {project.casefold()}:
            raise ValueError(f"{project} TRX identifies assemblies {sorted(assemblies)}")
        tests = root.findall("./{*}Results/{*}UnitTestResult")
        total, executed, passed = (int(counters.attrib[key]) for key in ("total", "executed", "passed"))
        if ((total, executed, passed, len(tests)) != (expected,) * 4
                or any(test.attrib["outcome"] != "Passed" for test in tests)):
            raise ValueError(f"{project}: expected {expected} passing cases; "
                             f"TRX has {total} total, {executed} executed, {passed} passed and {len(tests)} results")

    print(f"Verified TRX results for {sum(EXPECTED_TESTS.values())} non-hardware cases across {len(reports)} test projects.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Verify the Windows non-hardware regression reports.")
    parser.add_argument("source", type=Path, help="Directory containing the test projects")
    parser.add_argument("prefix", help="TRX filename prefix for the current Actions run and attempt")
    args = parser.parse_args()
    try:
        verify_reports(args.source, args.prefix)
    except (ValueError, KeyError, ET.ParseError, OSError) as error:
        parser.exit(1, f"Regression coverage check failed: {error}\n")
