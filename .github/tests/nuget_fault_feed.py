"""Loopback NuGet V3 host for the official release workflow regression."""

import argparse
import hashlib
import io
import json
from email import policy
from email.parser import BytesParser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from time import sleep, time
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


def get_receipt(state):
    return json.loads((state / "accepted-timeout.json").read_text(encoding="utf-8"))


class FaultFeed(Feed):
    def do_GET(self):
        if self.path == "/v3/index.json":
            return super().do_GET()
        for identity in self.server.packages:
            name = filename(*identity)
            if self.path != f"/flat/{identity[0]}/{identity[1]}/{name}":
                continue
            path = self.server.state / name
            stamp = time()
            withheld_from_index = (self.server.held_package == identity
                                   and not (self.server.state / "index-visible").exists())
            hidden = withheld_from_index or self.server.visible_after.get(identity, 0) > stamp
            found = path.is_file() and not hidden
            record(self.server.state, "queries.jsonl", {
                "attempt": self.server.attempt, "id": identity[0], "version": identity[1],
                "status": 200 if found else 404, "time": stamp, "hidden": hidden,
            })
            if found:
                self.reply(200, path.read_bytes())
            else:
                self.reply(404)
            return
        self.reply(404)

    def do_PUT(self):
        if self.path.rstrip("/") != "/api/v2/package" or self.headers.get("X-NuGet-ApiKey") != "fixture-only":
            self.reply(403)
            return
        try:
            header = f"Content-Type: {self.headers['Content-Type']}\r\nMIME-Version: 1.0\r\n\r\n"
            parts = BytesParser(policy=policy.default).parsebytes(header.encode() + self.read_upload())
            data = next(parts.iter_parts()).get_payload(decode=True)
            identity = package_name(data)
        except (AttributeError, StopIteration, ValueError):
            record(self.server.state, "pushes.jsonl", {"attempt": self.server.attempt, "status": 400})
            self.reply(400)
            return
        stamp = time()
        path = self.server.state / filename(*identity)
        withheld = False
        if self.server.packages.get(identity) != (sha(data), len(data)):
            status = 400
        elif self.server.scenario == "conflict":
            status = 423
        elif path.exists():
            status = 409
        elif self.server.attempt == 1:
            if self.server.visible_after:
                status = 423
            else:
                status = 201
                withheld = True
                path.write_bytes(data)
                self.server.visible_after[identity] = stamp + 32
                receipt = {"id": identity[0], "version": identity[1], "sha256": sha(data),
                           "accepted_at": stamp, "visible_at": self.server.visible_after[identity]}
                (self.server.state / "accepted-timeout.json").write_text(json.dumps(receipt), encoding="utf-8")
        else:
            status = 201
            path.write_bytes(data)
        record(self.server.state, "pushes.jsonl", {
            "attempt": self.server.attempt, "id": identity[0], "version": identity[1],
            "status": status, "sha256": sha(data), "time": stamp,
            "response": "withheld" if withheld else "sent",
        })
        if withheld:
            # Exceed the publisher's two-second timeout after persisting the submitted bytes.
            self.close_connection = True
            sleep(10)
            return
        self.reply(status)


def serve(state, packages, attempt, ready, scenario):
    state.mkdir(parents=True, exist_ok=True)
    with ThreadingHTTPServer(("127.0.0.1", 0), FaultFeed) as server:
        server.state = state
        server.packages = package_list(packages)
        server.limit = max(size for _, size in server.packages.values()) + 128 * 1024
        server.attempt = attempt
        server.scenario = scenario
        server.visible_after = {}
        server.held_package = None
        if scenario == "timeout" and attempt == 2:
            receipt = get_receipt(state)
            server.held_package = (receipt["id"], receipt["version"])
            assert not (state / "index-visible").exists()
        if scenario == "timeout" and attempt == 3:
            receipt = get_receipt(state)
            proof = json.loads((state / "visibility-confirmed.json").read_text(encoding="utf-8"))
            assert proof["id"] == receipt["id"] and proof["sha256"].lower() == receipt["sha256"] and proof["after"] == 200
        if scenario == "conflict":
            assert attempt == 1
            identity = max(server.packages)
            name = filename(*identity)
            path = state / name
            source, = (candidate for candidate in packages.glob("*.nupkg") if candidate.name.lower() == name)
            path.write_bytes(source.read_bytes())
            with ZipFile(path, "a") as modified:
                modified.writestr("content/fixture-conflicting-content.txt", "Different package contents for the same identity.\n")
            assert package_name(path.read_bytes()) == identity
            (state / "conflict.json").write_text(json.dumps({"id": identity[0], "version": identity[1],
                                                           "sha256": sha(path.read_bytes())}), encoding="utf-8")
        server.base = f"http://127.0.0.1:{server.server_port}"
        ready.write_text(server.base + "/v3/index.json", encoding="utf-8")
        server.serve_forever()


def audit(state, packages, attempt, artifact, outcome, scenario):
    expected = {package_id: value[0] for (package_id, _), value in package_list(packages).items()}
    journal = read_events(state, "pushes.jsonl")
    queries = read_events(state, "queries.jsonl")
    published = {package_name(path.read_bytes())[0]: sha(path.read_bytes()) for path in state.glob("*.nupkg")}
    receipt_path = state / "original-artifact.json"
    if scenario == "conflict":
        conflict = json.loads((state / "conflict.json").read_text(encoding="utf-8"))
        package = conflict["id"]
        assert attempt == 1 and outcome == "failure" and not journal, journal
        assert published == {package: conflict["sha256"]} and published[package] != expected[package], published
        assert any(item["id"] == package and item["version"] == conflict["version"] and item["status"] == 200
                   for item in queries), queries
        assert any(item["id"] != package and item["status"] == 404 for item in queries), queries
        original = {"artifact_id": artifact, "package_hashes": expected}
        event = conflict
    else:
        receipt = get_receipt(state)
        package = receipt["id"]
        first, *resumed = journal
        assert (first["attempt"], first["status"], first["response"], first["id"]) == (1, 201, "withheld", package), journal
        assert any(item["attempt"] == 1 and item["id"] == package and item["status"] == 404 and item["hidden"]
                   and receipt["accepted_at"] < item["time"] < receipt["visible_at"] for item in queries), queries
        assert receipt["sha256"] == expected[package] and all(entry["sha256"] == expected[entry["id"]] for entry in journal)
        if attempt == 1:
            assert outcome == "failure" and not resumed and published == {package: expected[package]}, journal
            original = {"artifact_id": artifact, "package_hashes": expected}
            receipt_path.write_text(json.dumps(original), encoding="utf-8")
        else:
            original = json.loads(receipt_path.read_text(encoding="utf-8"))
            assert original["package_hashes"] == expected and original["artifact_id"] != artifact, original
            accepted_queries = [item for item in queries if item["attempt"] == attempt and item["id"] == package]
            if attempt == 2:
                assert outcome == "failure" and not resumed and published == {package: expected[package]}, journal
                assert [item["status"] for item in accepted_queries] == [404] * 4, accepted_queries
                assert all(item["hidden"] for item in accepted_queries), accepted_queries
            else:
                assert attempt == 3 and outcome == "success" and published == expected, journal
                assert [item["status"] for item in accepted_queries] == [200], accepted_queries
                missing = set(expected) - {package}
                assert len(resumed) == len(missing) and {entry["id"] for entry in resumed} == missing, resumed
                assert all(entry["attempt"] == 3 and entry["status"] == 201 for entry in resumed), resumed
        event = receipt

    report = {"attempt": attempt, "scenario": scenario, "original_artifact_id": original["artifact_id"],
              "artifact": {"artifact_id": artifact, "package_hashes": expected},
              "published": sorted(published), "pushes": journal, "queries": queries, "event": event}
    (state / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{scenario} attempt {attempt}: {len(journal)} PUTs, {len(published)} stored packages.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    server = commands.add_parser("serve")
    server.add_argument("state", type=Path)
    server.add_argument("packages", type=Path)
    server.add_argument("attempt", type=int)
    server.add_argument("ready", type=Path)
    server.add_argument("scenario", choices=("timeout", "conflict"))
    check = commands.add_parser("audit")
    check.add_argument("state", type=Path)
    check.add_argument("packages", type=Path)
    check.add_argument("attempt", type=int)
    check.add_argument("artifact")
    check.add_argument("outcome")
    check.add_argument("scenario", choices=("timeout", "conflict"))
    args = parser.parse_args()
    if args.command == "serve":
        serve(args.state, args.packages, args.attempt, args.ready, args.scenario)
    else:
        audit(args.state, args.packages, args.attempt, args.artifact, args.outcome, args.scenario)

