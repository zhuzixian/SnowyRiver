import json
from pathlib import Path
import re
import sys


def change_manifest_size(directory):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert original["attempt"] == 1 and len(original["packages"]) == 54
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", original["ref"])
    package_id = "SnowyRiver.WPF.Prism.JsonConfigs"
    [record] = [p for p in original["packages"] if p["id"] == package_id]
    old_size = record["size"]
    assert type(old_size) is int and (directory / record["file"]).stat().st_size == old_size
    old_record = json.dumps(record, separators=(",", ":")).encode("utf-8")
    assert original_bytes.count(old_record) == 1
    record["size"] = old_size + 1
    new_record = json.dumps(record, separators=(",", ":")).encode("utf-8")
    updated_bytes = original_bytes.replace(old_record, new_record, 1)
    assert json.loads(updated_bytes) == original
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"package": package_id, "original_size": old_size, "supplied_size": record["size"],
                      "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_manifest_size(Path(sys.argv[1]))
