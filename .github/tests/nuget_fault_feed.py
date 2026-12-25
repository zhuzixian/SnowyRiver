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


class RecordingFeed(Feed):
    def do_GET(self):
        if self.path == "/v3/index.json":
            return super().do_GET()
        for identity in self.server.packages:
            name = filename(*identity)
            if self.path != f"/flat/{identity[0]}/{identity[1]}/{name}":
                continue
            file = self.server.state / name
            status = 200 if file.is_file() else 404
            data = file.read_bytes() if status == 200 else b""
            record(self.server.state, "queries.jsonl", {
                "attempt": self.server.attempt, "id": identity[0], "version": identity[1],
                "status": status, "sha256": sha(data) if status == 200 else None, "time": time(),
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
        elif attempt == 1:
            package.write_bytes(data)
            event["accepted"] = True
            status = 201
        else:
            status = 423
        record(state, "pushes.jsonl", event | {"status": status})
        self.reply(status)


def feed_hashes(state):
    return {package_name(path.read_bytes()): sha(path.read_bytes()) for path in state.glob("*.nupkg")}


def serve(state, packages, attempt, ready, scenario):
    assert scenario == "fifth409" and attempt in (1, 23, 25)
    state.mkdir(parents=True, exist_ok=True)
    with ThreadingHTTPServer(("127.0.0.1", 0), RecordingFeed) as server:
        server.state = state
        server.packages = package_list(packages)
        assert len(server.packages) == 54
        assert all(version.startswith("0.0.0-recovery-e2e.") and version.endswith(".fifth409")
                   and not {"test", "tests"}.intersection(name.split("."))
                   for name, version in server.packages)
        expected = {identity: value[0] for identity, value in server.packages.items()}
        assert feed_hashes(state) == ({} if attempt == 1 else expected)
        server.limit = max(size for _, size in server.packages.values()) + 128 * 1024
        server.attempt = attempt
        server.base = f"http://127.0.0.1:{server.server_port}"
        ready.write_text(server.base + "/v3/index.json", encoding="utf-8")
        server.serve_forever()


def audit(state, packages, attempt, artifact, outcome, scenario):
    assert scenario == "fifth409" and attempt in (1, 23, 25) and outcome == "success"
    expected = {identity: value[0] for identity, value in package_list(packages).items()}
    assert feed_hashes(state) == expected and len(expected) == 54
    journal = read_events(state, "pushes.jsonl")
    queries = read_events(state, "queries.jsonl")
    assert len(journal) == len(expected)
    assert {(row["id"], row["version"]) for row in journal} == expected.keys()
    assert all(row["attempt"] == 1 and row["accepted"] and row["status"] == 201
               and row["sha256"] == expected[row["id"], row["version"]]
               for row in journal)
    current = [row for row in queries if row["attempt"] == attempt]
    assert len(current) == len(expected) and {(row["id"], row["version"]) for row in current} == expected.keys()
    if attempt == 1:
        assert all(row["status"] == 404 for row in current)
    else:
        assert all(row["status"] == 200 and row["sha256"] == expected[row["id"], row["version"]] for row in current)
    report = {"attempt": attempt, "scenario": scenario, "artifact_id": artifact,
              "packages": {name: digest for (name, _), digest in expected.items()},
              "pushes": journal, "queries": queries}
    (state / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"Attempt {attempt}: {sum(row['attempt'] == attempt for row in journal)} PUTs, {len(current)} packages verified.")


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
