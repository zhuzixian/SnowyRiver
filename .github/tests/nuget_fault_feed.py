"""Loopback NuGet V3 host for the official release workflow regression."""

import argparse
import hashlib
import io
import json
from email import policy
from email.parser import BytesParser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from time import monotonic_ns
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


conflict_id = "snowyriver.accounts.core"
scenarios = ("matching", "different", "missing")


class ConflictFeed(Feed):
    def do_GET(self):
        if self.path == "/v3/index.json":
            return super().do_GET()
        for package_id, version in self.server.packages:
            name = filename(package_id, version)
            if self.path != f"/flat/{package_id}/{version}/{name}":
                continue
            file = self.server.state / name
            if package_id == conflict_id and self.server.conflict_seen:
                self.server.conflict_queries += 1
            held = package_id == conflict_id and self.server.conflict_queries < 2
            status = 200 if file.is_file() and not held else 404
            data = file.read_bytes() if status == 200 else b""
            record(self.server.state, "queries.jsonl", {
                "id": package_id, "version": version, "status": status,
                "sha256": sha(data) if status == 200 else None, "time": monotonic_ns(),
            })
            self.reply(status, data)
            return
        self.reply(404)

    def do_PUT(self):
        state = self.server.state
        event = {"path": self.path, "time": monotonic_ns(), "accepted": False}
        if self.path.rstrip("/") != "/api/v2/package" or self.headers.get("X-NuGet-ApiKey") != "fixture-only":
            record(state, "pushes.jsonl", event | {"status": 403})
            self.reply(403)
            return
        try:
            header = f"Content-Type: {self.headers['Content-Type']}\r\nMIME-Version: 1.0\r\n\r\n"
            part, = BytesParser(policy=policy.default).parsebytes(header.encode() + self.read_upload()).iter_parts()
            if part.get_content_type() != "application/octet-stream":
                raise ValueError("Unexpected package media type")
            data = part.get_payload(decode=True)
            identity = package_name(data)
        except (AttributeError, StopIteration, ValueError):
            record(state, "pushes.jsonl", event | {"status": 400})
            self.reply(400)
            return
        digest = sha(data)
        event.update(id=identity[0], version=identity[1], sha256=digest)
        package = state / filename(*identity)
        if self.server.packages.get(identity) != (digest, len(data)):
            status = 400
        elif identity[0] == conflict_id:
            if not self.server.conflict_seen and self.server.scenario != "missing":
                # A competing upload enters the feed after the publisher's preflight.
                package.write_bytes(self.server.competing_package)
            self.server.conflict_seen = True
            status = 409
        elif self.server.scenario == "matching" and self.server.conflict_queries >= 2 and not package.exists():
            package.write_bytes(data)
            event["accepted"] = True
            status = 201
        else:
            status = 423
        record(state, "pushes.jsonl", event | {"status": status})
        self.reply(status)


def serve(state, packages, attempt, ready, scenario):
    assert attempt == 1 and scenario in scenarios
    state.mkdir(parents=True, exist_ok=True)
    inventory = package_list(packages)
    assert len(inventory) == 54
    assert all(version.startswith("0.0.0-recovery-e2e.") and version.endswith(f".conflict409.{scenario}")
               and not {"test", "tests"}.intersection(name.split(".")) for name, version in inventory)
    (identity,) = (identity for identity in inventory if identity[0] == conflict_id)
    name = filename(*identity)
    original, = (candidate for candidate in packages.glob("*.nupkg") if candidate.name.lower() == name)
    competing = original.read_bytes()
    if scenario == "different":
        stream = io.BytesIO(competing)
        with ZipFile(stream, "a") as altered:
            altered.writestr("content/fixture-competing-content.txt", "Same package ID and version, different contents.\n")
        competing = stream.getvalue()
        assert package_name(competing) == identity and sha(competing) != inventory[identity][0]
    with ThreadingHTTPServer(("127.0.0.1", 0), ConflictFeed) as server:
        server.state = state
        server.packages = inventory
        server.limit = max(size for _, size in inventory.values()) + 128 * 1024
        server.scenario = scenario
        server.competing_package = competing
        server.conflict_seen = False
        server.conflict_queries = 0
        server.base = f"http://127.0.0.1:{server.server_port}"
        ready.write_text(server.base + "/v3/index.json", encoding="utf-8")
        server.serve_forever()


def audit(state, packages, attempt, artifact, outcome, scenario):
    assert attempt == 1 and scenario in scenarios
    expected = {name: value[0] for (name, _), value in package_list(packages).items()}
    published = {package_name(file.read_bytes())[0]: sha(file.read_bytes()) for file in state.glob("*.nupkg")}
    journal = read_events(state, "pushes.jsonl")
    queries = read_events(state, "queries.jsonl")
    first, *later = journal
    assert (first["id"], first["status"], first["accepted"], first["sha256"]) == (
        conflict_id, 409, False, expected[conflict_id]), journal
    preflight = [event for event in queries if event["time"] < first["time"]]
    assert len(preflight) == len(expected) and {event["id"] for event in preflight} == expected.keys()
    assert all(event["status"] == 404 for event in preflight)
    followup = [event for event in queries if event["id"] == conflict_id and event["time"] > first["time"]]
    if scenario == "matching":
        assert outcome == "success" and published == expected
        assert [event["status"] for event in followup] == [404, 200], followup
        assert followup[-1]["sha256"] == expected[conflict_id]
        assert len(later) == len(expected) - 1 and {event["id"] for event in later} == expected.keys() - {conflict_id}
        assert all(row["accepted"] and row["status"] == 201 and row["time"] > followup[-1]["time"]
                   and row["sha256"] == expected[row["id"]] for row in later)
    else:
        assert outcome == "failure" and not later, journal
        if scenario == "different":
            assert [event["status"] for event in followup] == [404, 200], followup
            assert set(published) == {conflict_id} and published[conflict_id] != expected[conflict_id]
            assert followup[-1]["sha256"] == published[conflict_id]
        else:
            assert [event["status"] for event in followup] == [404] * 4 and not published, followup
    report = {"scenario": scenario, "artifact_id": artifact, "package_hashes": expected,
              "conflict_id": conflict_id, "preflight": preflight, "followup": followup,
              "put_requests": journal, "stored_hashes": published}
    (state / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{scenario}: 409, subsequent GETs {[event['status'] for event in followup]}, "
          f"{len(later)} further PUTs, {len(published)} stored packages.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    server = commands.add_parser("serve")
    server.add_argument("state", type=Path)
    server.add_argument("packages", type=Path)
    server.add_argument("attempt", type=int)
    server.add_argument("ready", type=Path)
    server.add_argument("scenario", choices=scenarios)
    check = commands.add_parser("audit")
    check.add_argument("state", type=Path)
    check.add_argument("packages", type=Path)
    check.add_argument("attempt", type=int)
    check.add_argument("artifact")
    check.add_argument("outcome")
    check.add_argument("scenario", choices=scenarios)
    args = parser.parse_args()
    if args.command == "serve":
        serve(args.state, args.packages, args.attempt, args.ready, args.scenario)
    else:
        audit(args.state, args.packages, args.attempt, args.artifact, args.outcome, args.scenario)
