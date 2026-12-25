import hashlib
import json
from pathlib import Path
import re
import sys


def change_manifest_hash(directory):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert original["attempt"] == 1 and len(original["packages"]) == 54
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", original["ref"])
    package_id = "SnowyRiver.WPF.Prism.JsonConfigs"
    [record] = [p for p in original["packages"] if p["id"] == package_id]
    old_hash = record["sha256"]
    assert re.fullmatch(r"[0-9A-F]{64}", old_hash)
    assert hashlib.sha256((directory / record["file"]).read_bytes()).hexdigest().upper() == old_hash
    new_hash = ("1" if old_hash[0] == "0" else "0") + old_hash[1:]
    field = rb'("sha256"\s*:\s*")' + re.escape(old_hash.encode("ascii")) + rb'(")'
    updated_bytes, replacements = re.subn(
        field, lambda match: match[1] + new_hash.encode("ascii") + match[2], original_bytes
    )
    assert replacements == 1
    record["sha256"] = new_hash
    assert json.loads(updated_bytes) == original
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"package": package_id, "original_hash": old_hash, "supplied_hash": new_hash,
                      "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_manifest_hash(Path(sys.argv[1]))
