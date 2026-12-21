import argparse
from datetime import datetime, timedelta, timezone
import io
import json
import os
from pathlib import Path
import re
import subprocess
from urllib.parse import urlencode
from urllib.request import Request, urlopen
import zipfile


WORKFLOW = ".github/workflows/publish.yml"
ARTIFACT = "windows-verification"
RECEIPT = "windows-verification.json"
REQUIRED_STEPS = {
    "Restore and build",
    "Test Windows verification reuse rules",
    "Compare isolated, reordered and empty-directory tests",
    "Run the non-hardware regression suite",
    "Upload Windows verification receipt",
}


class GitHub:
    def __init__(self, repository):
        self.url = f"{os.environ['GITHUB_API_URL']}/repos/{repository}"
        self.token = os.environ["GH_TOKEN"]

    def read(self, path, limit):
        request = Request(self.url + path, headers={"Accept": "application/vnd.github+json"})
        # The artifact endpoint redirects to signed storage. Do not forward the GitHub token.
        request.add_unredirected_header("Authorization", f"Bearer {self.token}")
        with urlopen(request, timeout=12) as response:
            data = response.read(limit + 1)
        if len(data) > limit:
            raise ValueError("GitHub response exceeded its size limit")
        return data

    def json(self, path):
        return json.loads(self.read(path, 2 * 1024 * 1024))

    def receipt(self, artifact_id):
        data = self.read(f"/actions/artifacts/{artifact_id}/zip", 64 * 1024)
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            if archive.namelist() != [RECEIPT] or archive.getinfo(RECEIPT).file_size > 4096:
                raise ValueError("Unexpected Windows verification artifact contents")
            return json.loads(archive.read(RECEIPT))


def build_inputs():
    sdk_version = subprocess.check_output(["dotnet", "--version"], text=True).strip()
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?", sdk_version):
        raise ValueError("Could not determine the active .NET SDK version")
    return {
        "tree": subprocess.check_output(["git", "rev-parse", "HEAD^{tree}"], text=True).strip(),
        "configuration": os.environ["BUILD_CONFIGURATION"],
        "dotnet_version": os.environ["DOTNET_VERSION"],
        "sdk_version": sdk_version,
        "runner_arch": os.environ.get("RUNNER_ARCH"),
        "image_os": os.environ.get("ImageOS"),
        "image_version": os.environ.get("ImageVersion"),
    }


def run_identity(number, head_sha, run_id, attempt):
    return {"pr": number, "head_sha": head_sha, "run_id": run_id, "attempt": attempt}


def find_verification(github, repository_id, commit, inputs, now):
    if not all(inputs.values()):
        return None

    pulls = github.json(f"/commits/{commit}/pulls")
    merged = [pr for pr in pulls if pr["merged_at"] and pr["merge_commit_sha"] == commit
              and pr["base"]["ref"] == "main" and pr["base"]["repo"]["id"] == repository_id
              and (pr["head"]["repo"] or {}).get("id") == repository_id]
    if len(merged) != 1:
        return None

    pr = merged[0]
    head = pr["head"]
    query = urlencode({"event": "pull_request", "head_sha": head["sha"], "branch": head["ref"], "per_page": 10})
    runs = github.json(f"/actions/workflows/publish.yml/runs?{query}")["workflow_runs"]
    if not runs:
        return None

    # An older successful run cannot cover a newer unsuccessful attempt on this branch.
    run = runs[0]
    if (run["path"] != WORKFLOW or run["event"] != "pull_request" or run["head_sha"] != head["sha"]
            or run["head_branch"] != head["ref"] or run["repository"]["id"] != repository_id
            or (run["head_repository"] or {}).get("id") != repository_id
            or run["status"] != "completed" or run["conclusion"] != "success"):
        return None
    age = now - datetime.fromisoformat(run["updated_at"])
    if not timedelta(0) <= age <= timedelta(hours=24):
        return None

    run_id = run["id"]
    attempt = run["run_attempt"]
    jobs = github.json(f"/actions/runs/{run_id}/attempts/{attempt}/jobs")["jobs"]
    verify = [job for job in jobs if job["name"] == "verify" and job["conclusion"] == "success"]
    if len(verify) != 1 or not REQUIRED_STEPS <= {step["name"] for step in verify[0]["steps"]
                                               if step["conclusion"] == "success"}:
        return None

    artifacts = github.json(f"/actions/runs/{run_id}/artifacts?name={ARTIFACT}")["artifacts"]
    if len(artifacts) != 1 or artifacts[0]["expired"]:
        return None
    expected = {"inputs": inputs, **run_identity(pr["number"], head["sha"], run_id, attempt)}
    receipt = github.receipt(artifacts[0]["id"])
    if receipt == expected:
        return run_id
    recorded = receipt.get("inputs") if isinstance(receipt, dict) else None
    if isinstance(recorded, dict):
        differences = sorted(key for key in inputs if recorded.get(key) != inputs[key])
        if differences:
            print(f"Windows verification inputs differ: {', '.join(differences)}.")
    return None


def main():
    parser = argparse.ArgumentParser(description="Record or reuse Windows verification of an identical merged tree.")
    parser.add_argument("--record", type=Path)
    args = parser.parse_args()

    if args.record:
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
        identity = run_identity(event["number"], event["pull_request"]["head"]["sha"],
                                int(os.environ["GITHUB_RUN_ID"]), int(os.environ["GITHUB_RUN_ATTEMPT"]))
        inputs = build_inputs()
        args.record.write_text(json.dumps({"inputs": inputs, **identity}), encoding="utf-8")
        print(f"Recorded Windows verification for tree {inputs['tree']} using .NET SDK {inputs['sdk_version']}.")
        return

    try:
        inputs = build_inputs()
        print(f"Active .NET SDK: {inputs['sdk_version']} ({inputs['configuration']}).")
        run_id = find_verification(GitHub(os.environ["GITHUB_REPOSITORY"]), int(os.environ["GITHUB_REPOSITORY_ID"]),
                                   os.environ["GITHUB_SHA"], inputs, datetime.now(timezone.utc))
    except (KeyError, TypeError, ValueError, OSError, subprocess.SubprocessError, zipfile.BadZipFile) as error:
        print(f"Could not confirm prior Windows verification ({type(error).__name__}). Running the suite.")
        return

    if run_id is None:
        print("No matching Windows verification for this tree and runner image. Running the suite.")
        return

    with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
        output.write(f"run-id={run_id}\n")
    url = f"{os.environ['GITHUB_SERVER_URL']}/{os.environ['GITHUB_REPOSITORY']}/actions/runs/{run_id}"
    print(f"Reusing successful Windows verification for the same Git tree and build environment from {url}.")


if __name__ == "__main__":
    main()
