from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch


spec = spec_from_file_location("regression_results", Path(__file__).with_name("verify-regression-results.py"))
regression_results = module_from_spec(spec)
spec.loader.exec_module(regression_results)

# Only enough TRX data to exercise the inventory and filename checks.
PASSING_TRX = """<TestRun>
  <ResultSummary><Counters total="1" executed="1" passed="1" /></ResultSummary>
  <TestDefinitions><UnitTest storage="C:/tests/Fixture.Tests.dll" /></TestDefinitions>
  <Results><UnitTestResult outcome="Passed" /></Results>
</TestRun>"""


class RegressionReportTests(unittest.TestCase):
    def setUp(self):
        root = self.enterContext(TemporaryDirectory())
        self.source = Path(root)
        self.results = self.source / "Fixture.Tests" / "TestResults"
        self.results.mkdir(parents=True)
        self.enterContext(patch.object(regression_results, "EXPECTED_TESTS", {"Fixture.Tests": 1}))

    def write_report(self, prefix, content=PASSING_TRX, suffix="_net11.0.trx"):
        (self.results / f"{prefix}{suffix}").write_text(content, encoding="utf-8")

    def test_old_attempt_and_other_run_cannot_fill_a_missing_current_report(self):
        for prefix in ("non-hardware-12-1", "non-hardware-12-20", "non-hardware-13-2", "non-hardware"):
            self.write_report(prefix)
        with self.assertRaisesRegex(ValueError, "Missing regression reports for Fixture.Tests"):
            regression_results.verify_reports(self.source, "non-hardware-12-2")

    def test_current_report_can_pass_alongside_invalid_old_reports(self):
        self.write_report("non-hardware-12-1", "<TestRun>")
        self.write_report("non-hardware-12-2")
        regression_results.verify_reports(self.source, "non-hardware-12-2")

    def test_corrupt_or_duplicate_current_report_cannot_use_old_passing_report(self):
        self.write_report("non-hardware-12-1")
        self.write_report("non-hardware-12-2", "<TestRun>")
        with self.assertRaisesRegex(ValueError, "Invalid regression report .*non-hardware-12-2"):
            regression_results.verify_reports(self.source, "non-hardware-12-2")
        self.write_report("non-hardware-12-2")
        self.write_report("non-hardware-12-2", suffix="_duplicate.trx")
        with self.assertRaisesRegex(ValueError, "More than one report for Fixture.Tests"):
            regression_results.verify_reports(self.source, "non-hardware-12-2")
