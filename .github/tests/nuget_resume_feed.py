"""Temporary NuGet V3 source for the hosted publish-resume regression."""

import argparse
import hashlib
import io
import json
import os
from email import policy
from email.parser import BytesParser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import xml.etree.ElementTree as ET
from zipfile import ZipFile

PACKAGE_IDS = tuple(f"snowyriver.resumetest.{letter}" for letter in "abc")
VERSION = "1.0.0"
API_KEY = "fixture-only"


def digest(data):
    return hashlib.sha256(data).hexdigest()


def identify(data):
    with ZipFile(io.BytesIO(data)) as package:
        manifest, = (name for name in package.namelist() if name.endswith(".nuspec"))
        metadata = ET.fromstring(package.read(manifest)).find("metadata")
    return metadata.findtext("id").lower(), metadata.findtext("version")


def make_packages(target, attempt):
    target.mkdir(parents=True, exist_ok=True)
    for package_id in PACKAGE_IDS:
        with ZipFile(target / f"{package_id}.{VERSION}.nupkg", "w") as package:
            package.writestr(f"{package_id}.nuspec", f"""<?xml version="1.0"?>
<package><metadata>
<id>{package_id}</id><version>{VERSION}</version><authors>SnowyRiver Test</authors>
<description>Temporary release continuation fixture</description>
</metadata></package>""")
            package.writestr("content/receipt.txt", f"{package_id} packed on attempt {attempt}\n")


class FeedHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def result(self, status, body=b"", content_type="application/octet-stream"):
        self.send_response(status)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Content-Type", content_type)
        self.end_headers()
        if body:
            self.wfile.write(body)

    def do_GET(self):
        if self.path == "/v3/index.json":
            base = self.server.base
            index = {"version": "3.0.0", "resources": [
                {"@type": "PackageBaseAddress/3.0.0", "@id": base + "/flat/"},
                {"@type": "PackagePublish/2.0.0", "@id": base + "/api/v2/package"},
            ]}
            self.result(200, json.dumps(index).encode(), "application/json")
            return

        for package_id in PACKAGE_IDS:
            filename = f"{package_id}.{VERSION}.nupkg"
            if self.path == f"/flat/{package_id}/{VERSION}/{filename}":
                path = self.server.state / filename
                if path.is_file():
                    self.result(200, path.read_bytes())
                    return
        self.result(404)

    def read_upload(self):
        limit = 128 * 1024
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            payload = bytearray()
            while True:
                size = int(self.rfile.readline(128).split(b";", 1)[0], 16)
                if size == 0:
                    if self.rfile.readline(128) != b"\r\n":
                        raise ValueError("Unexpected chunk trailer")
                    return bytes(payload)
                if size < 0 or len(payload) + size > limit:
                    raise ValueError("Fixture upload exceeds the limit")
                payload.extend(self.rfile.read(size))
                if self.rfile.read(2) != b"\r\n":
                    raise ValueError("Invalid chunk boundary")

        length = int(self.headers.get("Content-Length", "0"))
        if not 0 < length <= limit:
            raise ValueError("Invalid upload length")
        return self.rfile.read(length)

    def do_PUT(self):
        if self.path.rstrip("/") != "/api/v2/package":
            self.result(404)
            return
        if self.headers.get("X-NuGet-ApiKey") != API_KEY:
            self.result(403)
            return
        try:
            payload = self.read_upload()
        except ValueError:
            self.result(400)
            return
        header = f"Content-Type: {self.headers['Content-Type']}\r\nMIME-Version: 1.0\r\n\r\n"
        parts = BytesParser(policy=policy.default).parsebytes(header.encode() + payload)
        data = next(parts.iter_parts()).get_payload(decode=True)
        package_id, version = identify(data)
        if (package_id not in PACKAGE_IDS) or version != VERSION:
            self.result(400)
            return

        name = f"{package_id}.{version}.nupkg"
        path = self.server.state / name
        if path.exists():
            status = 409
        elif self.server.attempt == 1 and package_id == PACKAGE_IDS[1]:
            status = 400
        else:
            path.write_bytes(data)
            status = 201

        entry = {"attempt": self.server.attempt, "id": package_id, "status": status, "sha256": digest(data)}
        with (self.server.state / "pushes.jsonl").open("a", encoding="utf-8") as journal:
            journal.write(json.dumps(entry) + "\n")
        self.result(status)


def serve(state, attempt, ready):
    state.mkdir(parents=True, exist_ok=True)
    with ThreadingHTTPServer(("127.0.0.1", 0), FeedHandler) as server:
        server.state = state
        server.attempt = attempt
        server.base = f"http://127.0.0.1:{server.server_port}"
        ready.write_text(server.base + "/v3/index.json", encoding="utf-8")
        server.serve_forever()


def audit(state, packages, attempt, artifact_id, outcome):
    expected = {identify(path.read_bytes())[0]: digest(path.read_bytes()) for path in packages.glob("*.nupkg")}
    assert set(expected) == set(PACKAGE_IDS), expected
    a, b, c = PACKAGE_IDS
    request_sequence = [(1, a, 201), (1, b, 400)]
    if attempt == 2:
        request_sequence.extend([(2, b, 201), (2, c, 201)])
    elif attempt != 1:
        raise ValueError(f"Unexpected test attempt {attempt}")
    journal = [json.loads(line) for line in (state / "pushes.jsonl").read_text(encoding="utf-8").splitlines()]
    assert [(e["attempt"], e["id"], e["status"]) for e in journal] == request_sequence, journal
    assert all(entry["sha256"] == expected[entry["id"]] for entry in journal), journal

    published = {identify(path.read_bytes())[0]: digest(path.read_bytes()) for path in state.glob("*.nupkg")}
    assert published == (expected if attempt == 2 else {a: expected[a]}), published
    assert outcome == ("success" if attempt == 2 else "failure"), outcome

    artifact = state / "original-artifact.json"
    evidence = {"artifact_id": artifact_id, "package_hashes": expected}
    if attempt == 1:
        artifact.write_text(json.dumps(evidence), encoding="utf-8")
        original = evidence
    else:
        original = json.loads(artifact.read_text(encoding="utf-8"))
        assert original["package_hashes"] == expected, evidence
        if "-all-" not in os.environ.get("GITHUB_REF_NAME", ""):
            assert original["artifact_id"] == artifact_id, evidence
    report = {"attempt": attempt, "original_artifact_id": original["artifact_id"],
              "artifact": evidence, "published": sorted(published), "pushes": journal}
    result = json.dumps(report, indent=2)
    (state / "report.json").write_text(result + "\n", encoding="utf-8")
    print(result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    make = commands.add_parser("make")
    make.add_argument("target", type=Path)
    make.add_argument("attempt", type=int)
    server = commands.add_parser("serve")
    server.add_argument("state", type=Path)
    server.add_argument("attempt", type=int)
    server.add_argument("ready", type=Path)
    verify = commands.add_parser("audit")
    verify.add_argument("state", type=Path)
    verify.add_argument("packages", type=Path)
    verify.add_argument("attempt", type=int)
    verify.add_argument("artifact_id")
    verify.add_argument("outcome")
    args = parser.parse_args()
    if args.command == "make":
        make_packages(args.target, args.attempt)
    elif args.command == "serve":
        serve(args.state, args.attempt, args.ready)
    else:
        audit(args.state, args.packages, args.attempt, args.artifact_id, args.outcome)
