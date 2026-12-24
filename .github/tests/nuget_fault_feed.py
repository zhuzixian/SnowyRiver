"""Loopback NuGet V3 host for the official release workflow regression."""

import argparse
import hashlib
import io
import json
from email import policy
from email.parser import BytesParser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from time import time
import xml.etree.ElementTree as ET
from zipfile import ZipFile


def sha(data):
    return hashlib.sha256(data).hexdigest()


def package_name(data):
    with ZipFile(io.BytesIO(data)) as package:
        manifest, = (name for name in package.namelist() if "/" not in name and name.endswith(".nuspec"))
        metadata = ET.fromstring(package.read(manifest)).find("{*}metadata")
    return metadata.findtext("{*}id").lower(), metadata.findtext("{*}version").lower()


def package_list(path):
    items = {}
    for file in path.glob("*.nupkg"):
        data = file.read_bytes()
        identity = package_name(data)
        assert identity not in items, identity
        items[identity] = (sha(data), len(data))
    assert len(items) >= 3, items
    assert len({version for _, version in items}) == 1, items
    return items


def filename(package_id, version):
    return f"{package_id}.{version}.nupkg"


class Feed(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def reply(self, status, data=b"", content_type="application/octet-stream"):
        self.send_response(status)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Content-Type", content_type)
        self.end_headers()
        if data:
            self.wfile.write(data)

    def do_GET(self):
        if self.path == "/v3/index.json":
            base = self.server.base
            index = {"version": "3.0.0", "resources": [
                {"@type": "PackageBaseAddress/3.0.0", "@id": base + "/flat/"},
                {"@type": "PackagePublish/2.0.0", "@id": base + "/api/v2/package"},
            ]}
            self.reply(200, json.dumps(index).encode(), "application/json")
            return
        for package_id, version in self.server.packages:
            name = filename(package_id, version)
            if self.path == f"/flat/{package_id}/{version}/{name}":
                path = self.server.state / name
                if path.is_file():
                    self.reply(200, path.read_bytes())
                    return
                break
        self.reply(404)

    def read_upload(self):
        limit = self.server.limit
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            body = bytearray()
            while True:
                size = int(self.rfile.readline(128).split(b";", 1)[0], 16)
                if not size:
                    if self.rfile.readline(128) != b"\r\n":
                        raise ValueError("Unexpected chunk trailer")
                    return bytes(body)
                if size < 0 or len(body) + size > limit:
                    raise ValueError("Payload is too large")
                body.extend(self.rfile.read(size))
                if self.rfile.read(2) != b"\r\n":
                    raise ValueError("Invalid chunk boundary")

        length = int(self.headers.get("Content-Length", "0"))
        if not 0 < length <= limit:
            raise ValueError("Invalid upload length")
        return self.rfile.read(length)

def record(state, logfile, event):
    with (state / logfile).open("a", encoding="utf-8") as stream:
        stream.write(json.dumps(event) + "\n")


def read_events(state, logfile):
    path = state / logfile
    if not path.exists():
        return []
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]


initial_successes = 3


def get_receipt(state):
    return json.loads((state / "conflict-409.json").read_text(encoding="utf-8"))


class FaultFeed(Feed):
    def do_GET(self):
        if self.path == "/v3/index.json":
            return super().do_GET()
        for identity in self.server.packages:
            name = filename(*identity)
            if self.path != f"/flat/{identity[0]}/{identity[1]}/{name}":
                continue
            file = self.server.state / name
            marker = self.server.state / "temporarily-hidden.json"
            temporarily_hidden = json.loads(marker.read_text(encoding="utf-8")) if marker.is_file() else None
            hidden = (identity == self.server.held_package and not (self.server.state / "index-visible").exists())
            if temporarily_hidden and identity == (temporarily_hidden["id"], temporarily_hidden["version"]):
                hidden = True
            status = 200 if file.is_file() and not hidden else 404
            data = file.read_bytes() if status == 200 else b""
            record(self.server.state, "queries.jsonl", {
                "attempt": self.server.attempt, "id": identity[0], "version": identity[1],
                "status": status, "sha256": sha(data) if status == 200 else None, "time": time(), "hidden": hidden,
            })
            self.reply(status, data)
            return
        self.reply(404)

    def do_PUT(self):
        state = self.server.state
        attempt = self.server.attempt
        event = {"attempt": attempt, "path": self.path, "accepted": False}
        if self.path.rstrip("/") != "/api/v2/package" or self.headers.get("X-NuGet-ApiKey") != "fixture-only":
            record(state, "pushes.jsonl", event | {"status": 403})
            self.reply(403)
            return
        try:
            header = f"Content-Type: {self.headers['Content-Type']}\r\nMIME-Version: 1.0\r\n\r\n"
            part, = BytesParser(policy=policy.default).parsebytes(header.encode() + self.read_upload()).iter_parts()
            if part.get_content_type() != "application/octet-stream":
                raise ValueError("Unexpected package content type")
            data = part.get_payload(decode=True)
            identity = package_name(data)
        except (AttributeError, StopIteration, ValueError):
            record(state, "pushes.jsonl", event | {"status": 400})
            self.reply(400)
            return
        digest = sha(data)
        event.update(id=identity[0], version=identity[1], sha256=digest, time=time())
        package = state / filename(*identity)
        if self.server.packages.get(identity) != (digest, len(data)):
            status = 400
        elif package.exists():
            status = 409
        elif attempt == 1 and len(self.server.initial_ids) < initial_successes:
            package.write_bytes(data)
            self.server.initial_ids.append(identity[0])
            event["accepted"] = True
            status = 201
        elif attempt == 1 and self.server.held_package is None:
            # The competing upload uses the same ID and version with a different ZIP entry.
            stream = io.BytesIO(self.server.originals[identity].read_bytes())
            with ZipFile(stream, "a") as variant:
                variant.writestr("content/fixture-competing-content.txt", "Different bytes at the same NuGet ID and version.\n")
            competing = stream.getvalue()
            assert package_name(competing) == identity and sha(competing) != digest
            package.write_bytes(competing)
            self.server.held_package = identity
            receipt = {"id": identity[0], "version": identity[1], "sha256": sha(competing),
                       "original_sha256": digest, "conflict_at": event["time"],
                       "initial_ids": self.server.initial_ids}
            (state / "conflict-409.json").write_text(json.dumps(receipt), encoding="utf-8")
            status = 409
        elif attempt == 4 and (state / "repair-confirmed.json").is_file():
            package.write_bytes(data)
            event["accepted"] = True
            status = 201
        else:
            status = 423
        record(state, "pushes.jsonl", event | {"status": status})
        self.reply(status)


def serve(state, packages, attempt, ready, scenario):
    assert scenario == "fifth409" and attempt in (*range(1, 10), 11, 13, 15, 17, 19)
    state.mkdir(parents=True, exist_ok=True)
    with ThreadingHTTPServer(("127.0.0.1", 0), FaultFeed) as server:
        server.state = state
        server.packages = package_list(packages)
        assert len(server.packages) == 54
        assert all(version.startswith("0.0.0-recovery-e2e.") and version.endswith(".fifth409")
                   and not {"test", "tests"}.intersection(package_id.split("."))
                   for package_id, version in server.packages)
        server.originals = {package_name(file.read_bytes()): file for file in packages.glob("*.nupkg")}
        server.limit = max(size for _, size in server.packages.values()) + 128 * 1024
        server.attempt = attempt
        server.held_package = None
        server.initial_ids = []
        if attempt > 1:
            receipt = get_receipt(state)
            server.held_package = receipt["id"], receipt["version"]
            stored_hash = receipt["original_sha256"] if attempt >= 4 else receipt["sha256"]
            assert sha((state / filename(*server.held_package)).read_bytes()) == stored_hash
            assert (state / "index-visible").exists() == (attempt >= 3)
        if attempt >= 3:
            proof = json.loads((state / "visibility-confirmed.json").read_text(encoding="utf-8"))
            assert (proof["id"], proof["before"], proof["after"], proof["sha256"].lower()) == (
                receipt["id"], 404, 200, receipt["sha256"])
        if attempt >= 4:
            repair = json.loads((state / "repair-confirmed.json").read_text(encoding="utf-8"))
            assert (repair["id"], repair["version"], repair["before"], repair["after"]) == (
                receipt["id"], receipt["version"], 200, 200)
            assert (repair["before_sha256"].lower(), repair["after_sha256"].lower()) == (
                receipt["sha256"], receipt["original_sha256"])
            assert sha((state / "conflicting-package.bin").read_bytes()) == receipt["sha256"]
        if attempt >= 5:
            accepted = {package_name(path.read_bytes()): sha(path.read_bytes()) for path in state.glob("*.nupkg")}
            expected = {identity: value[0] for identity, value in server.packages.items()}
            if attempt == 8:
                replacement = json.loads((state / "replaced-after-seventh.json").read_text(encoding="utf-8"))
                identity = replacement["id"], replacement["version"]
                assert replacement["before_sha256"].lower() == expected[identity]
                assert replacement["after_sha256"].lower() != expected[identity]
                expected[identity] = replacement["after_sha256"].lower()
            assert accepted == expected
        marker = state / "temporarily-hidden.json"
        assert marker.exists() == (attempt == 6)
        if attempt >= 6:
            hidden = json.loads((state / "hidden-after-fifth.json").read_text(encoding="utf-8"))
            hidden_identity = hidden["id"], hidden["version"]
            assert (hidden["before"], hidden["after"]) == (200, 404)
            assert hidden["sha256"].lower() == server.packages[hidden_identity][0]
            assert any(row["attempt"] == 4 and row["id"] == hidden["id"] and row["accepted"]
                       for row in read_events(state, "pushes.jsonl"))
            if attempt == 6:
                assert json.loads(marker.read_text(encoding="utf-8")) == hidden
            else:
                visible = json.loads((state / "visible-after-sixth.json").read_text(encoding="utf-8"))
                assert (visible["id"], visible["version"], visible["before"], visible["after"]) == (*hidden_identity, 404, 200)
                assert visible["sha256"].lower() == server.packages[hidden_identity][0]
        if attempt >= 8:
            replacement = json.loads((state / "replaced-after-seventh.json").read_text(encoding="utf-8"))
            assert (replacement["id"], replacement["version"]) == hidden_identity
            assert replacement["before"] == replacement["after"] == 200
            assert replacement["before_sha256"].lower() == server.packages[hidden_identity][0]
            assert sha((state / "replaced-package.bin").read_bytes()) == replacement["after_sha256"].lower()
            if attempt >= 9:
                restoration = json.loads((state / "restored-after-eighth.json").read_text(encoding="utf-8"))
                assert (restoration["id"], restoration["version"]) == hidden_identity
                assert restoration["before"] == restoration["after"] == 200
                assert restoration["before_sha256"].lower() == replacement["after_sha256"].lower()
                assert restoration["after_sha256"].lower() == server.packages[hidden_identity][0]
        server.base = f"http://127.0.0.1:{server.server_port}"
        ready.write_text(server.base + "/v3/index.json", encoding="utf-8")
        server.serve_forever()


def audit(state, packages, attempt, artifact, outcome, scenario):
    assert scenario == "fifth409"
    expected = {name: value[0] for (name, _), value in package_list(packages).items()}
    receipt = get_receipt(state)
    conflict_id = receipt["id"]
    journal = read_events(state, "pushes.jsonl")
    queries = read_events(state, "queries.jsonl")
    published = {package_name(path.read_bytes())[0]: sha(path.read_bytes()) for path in state.glob("*.nupkg")}
    initial, collision, later = journal[:initial_successes], journal[initial_successes], journal[initial_successes + 1:]
    initial_ids = receipt["initial_ids"]
    assert len(initial_ids) == initial_successes and [event["id"] for event in initial] == initial_ids
    assert all(row["attempt"] == 1 and row["accepted"] and row["status"] == 201
               and row["sha256"] == expected[row["id"]] for row in initial), journal
    assert (collision["attempt"], collision["id"], collision["accepted"], collision["status"]) == (
        1, conflict_id, False, 409), journal
    assert collision["sha256"] == receipt["original_sha256"] == expected[conflict_id]
    assert receipt["sha256"] != expected[conflict_id]
    stored_before_rerun = {name: expected[name] for name in initial_ids} | {conflict_id: receipt["sha256"]}
    history = state / "original-artifact.json"
    if attempt == 1:
        original = {"artifact_id": artifact, "package_hashes": expected}
        history.write_text(json.dumps(original), encoding="utf-8")
    else:
        original = json.loads(history.read_text(encoding="utf-8"))
        assert original["package_hashes"] == expected and original["artifact_id"] != artifact
        for name in initial_ids:
            seen = [row for row in queries if row["attempt"] == attempt and row["id"] == name]
            assert [row["status"] for row in seen] == [200] and seen[0]["sha256"] == expected[name], seen
    queried = [row for row in queries if row["attempt"] == attempt and row["id"] == conflict_id
               and (attempt != 1 or row["time"] >= receipt["conflict_at"])]
    if attempt <= 3:
        assert outcome == "failure" and not later and published == stored_before_rerun, journal
        if attempt < 3:
            assert [row["status"] for row in queried] == [404] * 4 and all(row["hidden"] for row in queried), queried
        else:
            assert [row["status"] for row in queried] == [200] and queried[0]["sha256"] == receipt["sha256"], queried
    else:
        source_contents = expected.copy()
        if attempt == 8:
            replacement = json.loads((state / "replaced-after-seventh.json").read_text(encoding="utf-8"))
            source_contents[replacement["id"]] = replacement["after_sha256"].lower()
        assert outcome == ("failure" if attempt in (6, 8) else "success") and published == source_contents
        assert [row["status"] for row in queried] == [200] and queried[0]["sha256"] == expected[conflict_id], queried
        missing = expected.keys() - stored_before_rerun.keys()
        assert len(later) == len(missing) and {row["id"] for row in later} == missing, later
        # Historical PUTs follow the attempt-four lookup, including when audited in attempt five.
        fourth_lookup = [row for row in queries if row["attempt"] == 4 and row["id"] == conflict_id]
        assert len(fourth_lookup) == 1 and fourth_lookup[0]["status"] == 200
        assert fourth_lookup[0]["sha256"] == expected[conflict_id]
        assert all(row["attempt"] == 4 and row["accepted"] and row["status"] == 201
                   and row["sha256"] == expected[row["id"]] and row["time"] > fourth_lookup[0]["time"]
                   for row in later), later
    if attempt >= 5:
        actual = [row for row in queries if row["attempt"] == attempt]
        assert not any(row["attempt"] == attempt for row in journal), journal
        if attempt == 6:
            hidden = json.loads((state / "temporarily-hidden.json").read_text(encoding="utf-8"))
            checks = [row for row in actual if row["id"] == hidden["id"]]
            remaining = [row for row in actual if row["id"] != hidden["id"]]
            assert [row["status"] for row in checks] == [404] * 4 and all(row["hidden"] for row in checks), checks
            assert len(remaining) == len(expected) - 1 and {row["id"] for row in remaining} == expected.keys() - {hidden["id"]}
            assert all(row["status"] == 200 and row["sha256"] == expected[row["id"]] for row in remaining), remaining
        else:
            assert len(actual) == len(expected) and {row["id"] for row in actual} == expected.keys(), actual
            assert all(row["status"] == 200 and row["sha256"] == source_contents[row["id"]] for row in actual), actual
    report = {"attempt": attempt, "scenario": scenario, "original_artifact_id": original["artifact_id"],
              "artifact": {"artifact_id": artifact, "package_hashes": expected}, "published": sorted(published),
              "pushes": journal, "queries": queries, "event": receipt}
    (state / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"Attempt {attempt}: {sum(row['attempt'] == attempt for row in journal)} PUTs, {len(published)} stored packages.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    server = commands.add_parser("serve")
    server.add_argument("state", type=Path)
    server.add_argument("packages", type=Path)
    server.add_argument("attempt", type=int)
    server.add_argument("ready", type=Path)
    server.add_argument("scenario")
    check = commands.add_parser("audit")
    check.add_argument("state", type=Path)
    check.add_argument("packages", type=Path)
    check.add_argument("attempt", type=int)
    check.add_argument("artifact")
    check.add_argument("outcome")
    check.add_argument("scenario")
    args = parser.parse_args()
    if args.command == "serve":
        serve(args.state, args.packages, args.attempt, args.ready, args.scenario)
    else:
        audit(args.state, args.packages, args.attempt, args.artifact, args.outcome, args.scenario)
