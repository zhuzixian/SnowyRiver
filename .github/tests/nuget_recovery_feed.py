"""Loopback NuGet V3 host for the official release workflow regression."""

import argparse
import hashlib
import io
import json
from email import policy
from email.parser import BytesParser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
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



INITIAL_ACCEPTED = 3


class RecoveryFeed(Feed):
    def do_GET(self):
        if self.path == "/v3/index.json":
            return super().do_GET()
        for identity, (digest, _) in self.server.packages.items():
            name = filename(*identity)
            if self.path != f"/flat/{identity[0]}/{identity[1]}/{name}":
                continue
            package = self.server.state / name
            data = package.read_bytes() if package.exists() else None
            status = 200 if data is not None else 404
            record(self.server.state, "queries.jsonl", {
                "attempt": self.server.attempt, "id": identity[0], "status": status,
                "sha256": sha(data) if data is not None else None,
            })
            self.reply(status, data or b"")
            return
        self.reply(404)

    def do_PUT(self):
        state = self.server.state
        event = {"attempt": self.server.attempt, "path": self.path, "accepted": False}
        status = 400
        try:
            if self.path.rstrip("/") != "/api/v2/package" or self.headers.get("X-NuGet-ApiKey") != "fixture-only":
                raise ValueError("Invalid fixture publish request")
            header = f"Content-Type: {self.headers['Content-Type']}\r\nMIME-Version: 1.0\r\n\r\n"
            part, = BytesParser(policy=policy.default).parsebytes(header.encode() + self.read_upload()).iter_parts()
            if part.get_content_type() != "application/octet-stream":
                raise ValueError("Unexpected upload content type")
            data = part.get_payload(decode=True)
            identity = package_name(data)
            digest = sha(data)
            event.update(id=identity[0], version=identity[1], sha256=digest)
            if self.server.packages.get(identity) != (digest, len(data)):
                raise ValueError("Upload is not one of the original packages")
            package = state / filename(*identity)
            if package.exists():
                status = 409
            elif self.server.attempt == 1 and len(list(state.glob("*.nupkg"))) == INITIAL_ACCEPTED:
                event["injected"] = True
            else:
                package.write_bytes(data)
                event["accepted"] = True
                status = 201
        except (AttributeError, ValueError, TypeError):
            pass
        record(state, "pushes.jsonl", event | {"status": status})
        self.reply(status)


def serve(state, packages, attempt, ready):
    assert attempt in (1, 3)
    state.mkdir(parents=True, exist_ok=True)
    expected = package_list(packages)
    assert len(expected) == 54
    assert all(version.startswith("0.0.0-recovery-e2e.") and version.endswith(".compact")
               and not {"test", "tests"}.intersection(package_id.split("."))
               for package_id, version in expected)
    assert len(list(state.glob("*.nupkg"))) == (0 if attempt == 1 else INITIAL_ACCEPTED)
    with ThreadingHTTPServer(("127.0.0.1", 0), RecoveryFeed) as server:
        server.state = state
        server.packages = expected
        server.limit = max(size for _, size in expected.values()) + 128 * 1024
        server.attempt = attempt
        server.base = f"http://127.0.0.1:{server.server_port}"
        ready.write_text(server.base + "/v3/index.json", encoding="utf-8")
        server.serve_forever()


def audit(state, packages, attempt, artifact, outcome):
    expected = {package_id: digest for (package_id, _), (digest, _) in package_list(packages).items()}
    stored = {package_name(file.read_bytes())[0]: sha(file.read_bytes()) for file in state.glob("*.nupkg")}
    pushes = read_events(state, "pushes.jsonl")
    queries = read_events(state, "queries.jsonl")
    initial = [event for event in pushes if event["attempt"] == 1]
    assert len(initial) == INITIAL_ACCEPTED + 1
    accepted = {row["id"]: row["sha256"] for row in initial[:-1]}
    assert len(accepted) == INITIAL_ACCEPTED
    assert all(row["accepted"] and row["status"] == 201 and accepted[row["id"]] == expected[row["id"]]
               for row in initial[:-1])
    rejected = initial[-1]
    assert rejected["status"] == 400 and rejected["injected"] and not rejected["accepted"]
    assert rejected["id"] not in accepted and rejected["sha256"] == expected[rejected["id"]]
    current = [event for event in pushes if event["attempt"] == attempt]
    current_queries = [event for event in queries if event["attempt"] == attempt]
    assert len(current_queries) == len(expected) == 54
    assert {event["id"] for event in current_queries} == set(expected)
    history = state / "original-artifact.json"
    if attempt == 1:
        assert outcome == "failure" and stored == accepted and current == pushes
        assert all(event["status"] == 404 for event in current_queries)
        original = {"artifact_id": artifact, "packages": expected}
        history.write_text(json.dumps(original), encoding="utf-8")
    else:
        assert attempt == 3 and outcome == "success" and stored == expected
        original = json.loads(history.read_text(encoding="utf-8"))
        assert original["artifact_id"] != artifact and original["packages"] == expected
        missing = expected.keys() - accepted.keys()
        assert len(current) == len(missing) and {event["id"] for event in current} == missing
        assert all(event["status"] == 201 and event["accepted"] and event["sha256"] == expected[event["id"]]
                   for event in current)
        assert all((event["status"], event["sha256"]) == (
            (200, accepted[event["id"]]) if event["id"] in accepted else (404, None)) for event in current_queries)
        assert len(pushes) == len(initial) + len(current)
    report = {"attempt": attempt, "artifact_id": artifact, "original_artifact_id": original["artifact_id"],
              "original_packages": expected, "stored": stored, "initial_accepts": accepted,
              "pushes": pushes, "queries": queries}
    (state / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"Attempt {attempt}: {len(current)} PUTs, {len(stored)} packages stored.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    server = commands.add_parser("serve")
    server.add_argument("state", type=Path)
    server.add_argument("packages", type=Path)
    server.add_argument("attempt", type=int)
    server.add_argument("ready", type=Path)
    check = commands.add_parser("audit")
    check.add_argument("state", type=Path)
    check.add_argument("packages", type=Path)
    check.add_argument("attempt", type=int)
    check.add_argument("artifact")
    check.add_argument("outcome")
    args = parser.parse_args()
    if args.command == "serve":
        serve(args.state, args.packages, args.attempt, args.ready)
    else:
        audit(args.state, args.packages, args.attempt, args.artifact, args.outcome)
