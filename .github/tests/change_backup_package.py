import hashlib
from io import BytesIO
import json
from pathlib import Path
import sys
from zipfile import ZipFile


def digest(contents):
    return hashlib.sha256(contents).hexdigest().upper()


def change_backup_package(directory):
    manifest = json.loads((directory / "nuget-release-manifest.json").read_bytes())
    [package] = [
        package for package in manifest["packages"]
        if package["id"].casefold() == "snowyriver.wpf.prism.jsonconfigs"
    ]
    path = directory / package["file"]
    contents = path.read_bytes()
    assert len(contents) == package["size"] and digest(contents) == package["sha256"]
    modified = bytearray(contents)
    with ZipFile(BytesIO(contents)) as archive:
        entry = archive.infolist()[0]
        local = entry.header_offset
        central = archive.start_dir
        assert contents[local:local + 4] == b"PK\x03\x04"
        assert contents[central:central + 4] == b"PK\x01\x02"
    # Toggle a timestamp bit in both ZIP headers. The package retains its size,
    # Nuspec, entry contents and validity, but differs from the manifest bytes.
    modified[local + 10] ^= 1
    modified[central + 12] ^= 1
    with ZipFile(BytesIO(modified)) as archive:
        assert archive.testzip() is None
    new_hash = digest(modified)
    assert new_hash != package["sha256"]
    path.write_bytes(modified)
    print(json.dumps({"file": package["file"], "size": package["size"],
                      "expected_sha256": package["sha256"], "supplied_sha256": new_hash}))


if __name__ == "__main__":
    change_backup_package(Path(sys.argv[1]))
