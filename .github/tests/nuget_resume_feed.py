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
            self.reply(400)
            return
        if self.server.packages.get(identity) != (sha(data), len(data)):
            self.reply(400)
            return
        path = self.server.state / filename(*identity)
        if path.exists():
            status = 409
        elif self.server.attempt in (1, 2) and sum(1 for _ in self.server.state.glob("*.nupkg")) >= (1 if self.server.attempt == 1 else 3):
            status = 400
        else:
            path.write_bytes(data)
            status = 201
        entry = {"attempt": self.server.attempt, "id": identity[0], "status": status, "sha256": sha(data)}
        with (self.server.state / "pushes.jsonl").open("a", encoding="utf-8") as journal:
            journal.write(json.dumps(entry) + "\n")
        self.reply(status)


def serve(state, packages, attempt, ready):
    state.mkdir(parents=True, exist_ok=True)
    with ThreadingHTTPServer(("127.0.0.1", 0), Feed) as server:
        server.state = state
        server.packages = package_list(packages)
        server.limit = max(size for _, size in server.packages.values()) + 128 * 1024
        server.attempt = attempt
        server.base = f"http://127.0.0.1:{server.server_port}"
        ready.write_text(server.base + "/v3/index.json", encoding="utf-8")
        server.serve_forever()


def audit(state, packages, attempt, artifact, outcome):
    expected = {package_id: value[0] for (package_id, _), value in package_list(packages).items()}
    journal = [json.loads(line) for line in (state / "pushes.jsonl").read_text(encoding="utf-8").splitlines()]
    assert attempt in (1, 2, 3), attempt
    assert all(1 <= entry["attempt"] <= attempt and entry["sha256"] == expected[entry["id"]]
               for entry in journal), journal
    assert [entry["attempt"] for entry in journal] == sorted(entry["attempt"] for entry in journal), journal

    accepted = set()
    for number in range(1, attempt + 1):
        block = [entry for entry in journal if entry["attempt"] == number]
        missing = set(expected) - accepted
        if number < 3:
            successes = 1 if number == 1 else 2
            assert [entry["status"] for entry in block] == [201] * successes + [400], block
        else:
            assert [entry["status"] for entry in block] == [201] * len(missing), block
            assert {entry["id"] for entry in block} == missing, block
        ids = [entry["id"] for entry in block]
        assert len(set(ids)) == len(ids) and set(ids) <= missing, block
        accepted.update(entry["id"] for entry in block if entry["status"] == 201)

    published = {}
    for path in state.glob("*.nupkg"):
        data = path.read_bytes()
        published[package_name(data)[0]] = sha(data)
    assert published == {name: expected[name] for name in accepted}, published
    assert outcome == ("success" if attempt == 3 else "failure"), outcome

    receipt = state / "original-artifact.json"
    if attempt == 1:
        original = {"artifact_id": artifact, "package_hashes": expected}
        receipt.write_text(json.dumps(original), encoding="utf-8")
    else:
        original = json.loads(receipt.read_text(encoding="utf-8"))
        assert original["package_hashes"] == expected and original["artifact_id"] != artifact, original

    report = {"attempt": attempt, "original_artifact_id": original["artifact_id"],
              "artifact": {"artifact_id": artifact, "package_hashes": expected},
              "published": sorted(published), "pushes": journal}
    (state / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"Verified {len(journal)} requests and {len(published)} published packages in attempt {attempt}.")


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
