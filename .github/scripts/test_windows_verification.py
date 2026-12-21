from datetime import datetime, timedelta, timezone
import os
import subprocess
import unittest
from unittest.mock import patch

from windows_verification import REQUIRED_STEPS, WORKFLOW, build_inputs, find_verification, run_identity


class FakeGitHub:
    def __init__(self, inputs, now):
        self.pulls = [{
            "number": 9,
            "merged_at": now.isoformat(),
            "merge_commit_sha": "merged",
            "base": {"ref": "main", "repo": {"id": 1}},
            "head": {"ref": "topic", "sha": "head", "repo": {"id": 1}},
        }]
        self.run = {
            "id": 18,
            "run_attempt": 2,
            "path": WORKFLOW,
            "event": "pull_request",
            "head_sha": "head",
            "head_branch": "topic",
            "repository": {"id": 1},
            "head_repository": {"id": 1},
            "status": "completed",
            "conclusion": "success",
            "updated_at": now.isoformat(),
        }
        self.runs = [self.run]
        self.steps = [{"name": step, "conclusion": "success"} for step in REQUIRED_STEPS]
        self.artifacts = [{"id": 33, "expired": False}]
        self.record = {"inputs": dict(inputs), **run_identity(9, "head", 18, 2)}

    def json(self, path):
        if path == "/commits/merged/pulls":
            return self.pulls
        if path == "/actions/workflows/publish.yml/runs?event=pull_request&head_sha=head&branch=topic&per_page=10":
            return {"workflow_runs": self.runs}
        if path == "/actions/runs/18/attempts/2/jobs":
            return {"jobs": [{"name": "verify", "conclusion": "success", "steps": self.steps}]}
        if path == "/actions/runs/18/artifacts?name=windows-verification":
            return {"artifacts": self.artifacts}
        raise AssertionError(path)

    def receipt(self, artifact_id):
        if artifact_id != 33:
            raise AssertionError(artifact_id)
        return self.record


class WindowsVerificationTests(unittest.TestCase):
    def setUp(self):
        self.inputs = {"tree": "same", "configuration": "Release", "dotnet_version": "11.0.x",
                       "sdk_version": "11.0.101",
                       "runner_arch": "X64", "image_os": "win25", "image_version": "20261213.340.1"}
        self.now = datetime(2026, 12, 21, tzinfo=timezone.utc)
        self.github = FakeGitHub(self.inputs, self.now)

    def verification(self):
        return find_verification(self.github, 1, "merged", self.inputs, self.now)

    def test_reuses_verified_snapshot(self):
        self.assertEqual(self.verification(), 18)

    def test_build_inputs_measure_the_selected_sdk_under_a_floating_range(self):
        with patch.dict(os.environ, {"BUILD_CONFIGURATION": "Release", "DOTNET_VERSION": "11.0.x"}), \
                patch.object(subprocess, "check_output", side_effect=["11.0.100\n", "same\n"]) as run:
            inputs = build_inputs()
        run.assert_any_call(["dotnet", "--version"], text=True)
        self.assertEqual(inputs["dotnet_version"], "11.0.x")
        self.assertEqual(inputs["sdk_version"], "11.0.100")

    def test_falls_back_on_receipt_without_the_selected_sdk(self):
        del self.github.record["inputs"]["sdk_version"]
        self.assertIsNone(self.verification())

    def test_falls_back_on_direct_push(self):
        self.github.pulls.clear()
        self.assertIsNone(self.verification())

    def test_falls_back_on_fork(self):
        self.github.pulls[0]["head"]["repo"]["id"] = 2
        self.assertIsNone(self.verification())

    def test_falls_back_on_unverified_inputs(self):
        for field in self.inputs:
            with self.subTest(field=field):
                self.github.record["inputs"] = {**self.inputs, field: "different"}
                self.assertIsNone(self.verification())

    def test_falls_back_on_missing_runner_image(self):
        self.inputs["image_version"] = None
        self.assertIsNone(self.verification())

    def test_falls_back_when_latest_attempt_failed(self):
        self.github.runs.insert(0, {**self.github.run, "id": 19, "conclusion": "failure"})
        self.assertIsNone(self.verification())

    def test_falls_back_on_stale_verification(self):
        self.github.run["updated_at"] = (self.now - timedelta(hours=25)).isoformat()
        self.assertIsNone(self.verification())

    def test_falls_back_if_isolation_was_skipped(self):
        steps = {step["name"]: step for step in self.github.steps}
        steps["Compare isolated, reordered and empty-directory tests"]["conclusion"] = "skipped"
        self.assertIsNone(self.verification())

    def test_falls_back_if_artifact_expired(self):
        self.github.artifacts[0]["expired"] = True
        self.assertIsNone(self.verification())

    def test_falls_back_if_artifact_is_from_another_attempt(self):
        self.github.record["attempt"] = 1
        self.assertIsNone(self.verification())
