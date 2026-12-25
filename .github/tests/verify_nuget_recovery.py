"""Run the real release workflow three times against a disposable loopback feed."""

import hashlib
import io
import json
import os
import re
import time
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen
from zipfile import ZipFile

PUBLISH = "publish.yml"
BACKUP = "backup-nuget-release.yml"
MANIFEST = "nuget-release-manifest.json"
RECOVER_STEP = "Recover the original packages from the independent backup"
PACK_STEP = "Pack the verified build"
PUBLISH_STEP = "Verify existing packages and publish missing packages"
AUDIT_STEP = "Audit the temporary feed"
CACHE_STEP = "Restore the original verified packages"


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def wait_for(read, label, seconds=720):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        result = read()
        if result:
            return result
        time.sleep(6)
    raise TimeoutError(f"Timed out waiting for {label}.")


def find_one(items, label):
    require(len(items) <= 1, f"More than one {label} matched.")
    return items[0] if items else None


def digest(data):
    return hashlib.sha256(data).hexdigest()


def package_hashes(archive):
    packages = {}
    with ZipFile(io.BytesIO(archive)) as zipped:
        for entry in zipped.infolist():
            if not entry.filename.endswith(".nupkg"):
                continue
            name = entry.filename.lower()
            require("/" not in name and "\\" not in name and name not in packages,
                    "Unexpected or duplicate package file in the archive.")
            require(not re.search(r"(^|\.)tests?(\.|$)", name), f"Unexpected test package: {name}.")
            packages[name] = digest(zipped.read(entry))
    return packages


def compare_fault(original, fault):
    with ZipFile(io.BytesIO(original)) as good, ZipFile(io.BytesIO(fault)) as bad:
        names = sorted(good.namelist())
        require(names == sorted(bad.namelist()) and len(names) == len(set(names)),
                "The backup's archive entry names changed.")
        require(all(good.read(name) == bad.read(name) for name in names if name != MANIFEST),
                "The fault changed the original package bytes.")
        reference = json.loads(good.read(MANIFEST))
        changed = json.loads(bad.read(MANIFEST))
        package = reference["packages"][0]
        package["version"] += ".altered"
        require(reference == changed, "The fixture did not change exactly one package version.")
        return package["id"]


class GitHub:
    def __init__(self):
        self.repository = os.environ["GITHUB_REPOSITORY"]
        self.base = f'{os.environ["GITHUB_API_URL"]}/repos/{self.repository}'
        self.token = os.environ["GH_TOKEN"]

    def request(self, path, method="GET", body=None, missing_ok=False):
        encoded = json.dumps(body).encode() if body is not None else None
        request = Request(self.base + path, data=encoded, method=method)
        # Do not forward the Actions token to the archive storage redirect.
        request.add_unredirected_header("Authorization", f"Bearer {self.token}")
        request.add_header("Accept", "application/vnd.github+json")
        request.add_header("X-GitHub-Api-Version", "2026-03-10")
        if encoded is not None:
            request.add_header("Content-Type", "application/json")
        tries = 4 if method == "GET" else 1
        for attempt in range(tries):
            try:
                with urlopen(request, timeout=40) as response:
                    return response.read()
            except HTTPError as error:
                if missing_ok and error.code == 404:
                    return None
                if attempt == tries - 1 or (error.code != 429 and error.code < 500):
                    detail = error.read(1000).decode(errors="replace")
                    raise RuntimeError(f"GitHub {method} {path} returned HTTP {error.code}: {detail}") from error
            except (URLError, TimeoutError):
                if attempt == tries - 1:
                    raise
            time.sleep(2 * (attempt + 1))

    def get(self, path, **query):
        suffix = f"?{urlencode(query)}" if query else ""
        return json.loads(self.request(path + suffix))

    def dispatch(self, workflow, tag, **inputs):
        self.request(f"/actions/workflows/{workflow}/dispatches", "POST", {"ref": tag, "inputs": inputs})

    def archive(self, artifact):
        data = self.request(f'/actions/artifacts/{artifact["id"]}/zip')
        require(artifact["digest"] == f"sha256:{digest(data)}", "GitHub archive digest differs.")
        return data


class RecoveryCheck:
    def __init__(self):
        self.api = GitHub()
        run = os.environ["GITHUB_RUN_ID"]
        attempt = os.environ["GITHUB_RUN_ATTEMPT"]
        self.commit = os.environ["GITHUB_SHA"]
        require(re.fullmatch(r"[1-9]\d*\.[1-9]\d*", f"{run}.{attempt}") and
                re.fullmatch(r"[a-f0-9]{40}", self.commit), "Invalid controller run identity.")
        self.tag = f"v0.0.0-recovery-e2e.manual.{run}.{attempt}"
        self.ref = f"refs/tags/{self.tag}"
        self.output = Path(os.environ["NUGET_RECOVERY_OUTPUT"])
        self.output.mkdir(parents=True, exist_ok=True)
        self.summary = Path(os.environ["GITHUB_STEP_SUMMARY"])

    def note(self, message):
        print(message, flush=True)
        with self.summary.open("a", encoding="utf-8") as stream:
            stream.write(message + "\n\n")

    def runs(self, workflow):
        data = self.api.get(f"/actions/workflows/{workflow}/runs",
                            event="workflow_dispatch", head_sha=self.commit, per_page=100)
        return [row for row in data["workflow_runs"] if self.matches(row, workflow)]

    def matches(self, row, workflow):
        return (row["head_branch"] == self.tag and row["head_sha"] == self.commit and
                row["path"] == f".github/workflows/{workflow}" and row["event"] == "workflow_dispatch")

    def artifact(self, run, name):
        rows = self.api.get(f"/actions/runs/{run}/artifacts", name=name)["artifacts"]
        return find_one([row for row in rows if row["name"] == name and not row["expired"]],
                        f"artifact named {name}")

    def back_up(self, before=()):
        title = f"NuGet backup for release run {self.release}"
        runs = [row for row in self.runs(BACKUP) if row["display_title"] == title]
        new = find_one([row for row in runs if row["id"] not in before], "independent backup run")
        if new is None or new["status"] != "completed":
            return None
        require(new["conclusion"] == "success" and runs[0]["id"] == new["id"],
                "The expected independent backup is not the latest successful backup.")
        return self.artifact(new["id"], f"nuget-release-backup-{self.release}")

    def require_original_backup(self, original):
        backup = self.artifact(original["workflow_run"]["id"], original["name"])
        require(backup is not None and backup["id"] == original["id"] and
                backup["digest"] == original["digest"], "The original independent backup changed.")

    def cache(self, key):
        # The cache service can report tag scopes with an extra refs/heads/ prefix.
        rows = self.api.get("/actions/caches", key=key)["actions_caches"]
        scopes = (self.ref, f"refs/heads/{self.ref}")
        return find_one([row for row in rows if row["key"] == key and row["ref"] in scopes], f"cache {key}")

    def jobs(self, attempt, result):
        def completed():
            run = self.api.get(f"/actions/runs/{self.release}")
            require(self.matches(run, PUBLISH) and run["run_attempt"] <= attempt,
                    "The isolated release run or attempt changed.")
            if run["run_attempt"] != attempt or run["status"] != "completed":
                return None
            require(run["conclusion"] == result, f"Unexpected conclusion on attempt {attempt}: {run['conclusion']}.")
            return run

        wait_for(completed, f"release attempt {attempt}")
        jobs = self.api.get(f"/actions/runs/{self.release}/attempts/{attempt}/jobs")["jobs"]
        require(sorted(job["name"] for job in jobs) == ["backup", "publish", "verify"],
                "Unexpected release job set.")
        (self.output / f"attempt-{attempt}-jobs.json").write_text(json.dumps(jobs, indent=2), encoding="utf-8")
        return {job["name"]: job for job in jobs}

    def step(self, job, name, result, logfile=None):
        step = find_one([row for row in job["steps"] if row["name"] == name], f"step {name}")
        require(step is not None and step["conclusion"] == result, f"{name} did not finish as {result}.")
        if logfile:
            log = self.api.request(f'/actions/jobs/{job["id"]}/steps/{step["number"]}/logs').decode("utf-8-sig")
            (self.output / logfile).write_text(log, encoding="utf-8")
            return log

    def rerun(self, previous):
        run = self.api.get(f"/actions/runs/{self.release}")
        require(self.matches(run, PUBLISH) and run["run_attempt"] == previous and
                run["status"] == "completed" and run["conclusion"] == "failure",
                "Refusing to retry a run other than the failed recovery fixture attempt.")
        self.api.request(f"/actions/runs/{self.release}/rerun", "POST", {"enable_debug_logging": False})

    def report(self, number):
        artifact = self.artifact(self.release, f"nuget-feed-attempt-{number}")
        require(artifact is not None, f"Missing temporary feed report for attempt {number}.")
        data = self.api.archive(artifact)
        with ZipFile(io.BytesIO(data)) as zipped:
            report = json.loads(zipped.read("report.json"))
        require(report["attempt"] == number, "The temporary feed report belongs to a different attempt.")
        (self.output / f"attempt-{number}-feed.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        return report, package_hashes(data)

    def run(self):
        self.api.request("/git/refs", "POST", {"ref": self.ref, "sha": self.commit})
        self.api.dispatch(PUBLISH, self.tag, recovery_test=True)
        release = wait_for(lambda: find_one(self.runs(PUBLISH), "dispatched release run"), "dispatched release")
        self.release = release["id"]
        self.note(f"[Isolated release run]({os.environ['GITHUB_SERVER_URL']}/{self.api.repository}/actions/runs/{self.release}) on `{self.tag}`.")
        package_key = f"verified-nuget-{self.release}-packages"
        feed_key = f"nuget-recovery-test-feed-{self.release}-attempt-1"

        first = self.jobs(1, "failure")
        require([first[name]["conclusion"] for name in ("verify", "backup", "publish")] ==
                ["success", "success", "failure"], "Attempt 1 did not stop during partial publication.")
        self.step(first["verify"], PACK_STEP, "success")
        self.step(first["publish"], AUDIT_STEP, "success")
        first_log = self.step(first["publish"], PUBLISH_STEP, "failure", "attempt-1-publish.log")
        first_report, partial_files = self.report(1)
        puts = first_report["pushes"]
        require(len(puts) == 4 and [event["status"] for event in puts] == [201, 201, 201, 400] and
                "was rejected (HTTP 400)" in first_log and len(partial_files) == 3,
                "Expected three accepted packages followed by the intentional rejection.")
        release_artifact = self.artifact(self.release, "nuget-packages")
        original = wait_for(self.back_up, "original independent backup")
        original_zip = self.api.archive(original)
        hashes = package_hashes(original_zip)
        require(release_artifact is not None and str(release_artifact["id"]) == first_report["artifact_id"] and
                package_hashes(self.api.archive(release_artifact)) == hashes and len(hashes) > len(partial_files) and
                all(hashes.get(name) == value for name, value in partial_files.items()),
                "The partial feed or release artifact does not match the original backup.")
        require(original["created_at"] <= first["publish"]["started_at"], "The backup was saved after publishing began.")
        self.note(f"Attempt 1: 3 packages accepted, then HTTP 400. Original backup: {original['id']}.")

        original_run = original["workflow_run"]["id"]
        self.api.dispatch(BACKUP, self.tag, release_run_id=str(self.release),
                          source_artifact_id=str(release_artifact["id"]), recovery_test_fault=True)
        fault = wait_for(lambda: self.back_up((original_run,)), "modified backup")
        changed_package = compare_fault(original_zip, self.api.archive(fault))
        self.require_original_backup(original)
        package_cache = wait_for(lambda: self.cache(package_key), "verified package cache")
        feed_cache = wait_for(lambda: self.cache(feed_key), "partial feed cache")
        self.api.request(f'/actions/artifacts/{release_artifact["id"]}', "DELETE")
        self.api.request(f'/actions/caches/{package_cache["id"]}', "DELETE")

        def packages_absent():
            saved_feed = self.cache(feed_key)
            return (self.artifact(self.release, "nuget-packages") is None and self.cache(package_key) is None
                    and saved_feed is not None and saved_feed["id"] == feed_cache["id"])

        wait_for(packages_absent, "package artifact and cache deletion", seconds=120)
        self.rerun(1)

        second = self.jobs(2, "failure")
        require([second[name]["conclusion"] for name in ("verify", "backup", "publish")] ==
                ["failure", "skipped", "skipped"], "Attempt 2 did not stop before the publish job.")
        self.step(second["verify"], PACK_STEP, "skipped")
        cache_log = self.step(second["verify"], CACHE_STEP, "success", "attempt-2-cache.log")
        recovery_log = self.step(second["verify"], RECOVER_STEP, "failure", "attempt-2-recovery.log")
        require("Cache not found for input keys" in cache_log and
                "The backup manifest differs from the original release manifest." in recovery_log and
                packages_absent() and self.artifact(self.release, "nuget-feed-attempt-2") is None,
                "Attempt 2 did not reject the changed manifest before packing and publishing.")
        self.note(f"Attempt 2: changed `package.version` for `{changed_package}` in backup {fault['id']}; pack and publish skipped, 0 PUT.")
        self.api.request(f'/actions/artifacts/{fault["id"]}', "DELETE")
        fault_run = fault["workflow_run"]["id"]
        wait_for(lambda: self.artifact(fault_run, fault["name"]) is None, "fault backup removal", seconds=120)
        self.require_original_backup(original)
        self.rerun(2)

        third = self.jobs(3, "success")
        require(all(job["conclusion"] == "success" for job in third.values()), "Attempt 3 did not finish successfully.")
        self.step(third["verify"], PACK_STEP, "skipped")
        recovery_log = self.step(third["verify"], RECOVER_STEP, "success", "attempt-3-recovery.log")
        require(f"Validated artifact {original['id']} against run {self.release} attempt 1" in recovery_log and
                f"Restored original packages from independent backup {original['id']}, run {original_run}." in recovery_log,
                "The final attempt did not recover the exact first-attempt backup.")
        self.step(third["publish"], AUDIT_STEP, "success")
        third_report, final_files = self.report(3)
        pushed = [event for event in third_report["pushes"] if event["attempt"] == 3]
        missing = first_report["original_packages"].keys() - first_report["initial_accepts"].keys()
        require(final_files == hashes and third_report["pushes"][:len(puts)] == puts and
                {event["id"] for event in pushed} == missing and len(pushed) == len(missing) and
                all(event["status"] == 201 and event["accepted"] for event in pushed),
                "The final feed did not contain the original packages after pushing only the missing ones.")
        self.require_original_backup(original)
        self.note(f"Attempt 3: recovered backup {original['id']}, skipped pack, verified {len(partial_files)} existing packages "
                  f"and pushed only the {len(pushed)} missing packages. All {len(hashes)} match the first attempt.")
        tag = self.api.get(f"/git/ref/tags/{self.tag}")
        require(tag["ref"] == self.ref and tag["object"]["sha"] == self.commit, "The test tag changed.")
        self.api.request(f"/git/refs/tags/{self.tag}", "DELETE")


if __name__ == "__main__":
    RecoveryCheck().run()
