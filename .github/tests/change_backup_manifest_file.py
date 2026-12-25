import json
from pathlib import Path
import re
import sys


def change_manifest_file(directory):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert original["attempt"] == 1 and len(original["packages"]) == 54
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", original["ref"])
    package_id = "SnowyRiver.WPF.Prism.JsonConfigs"
    [record] = [item for item in original["packages"] if item["id"] == package_id]
    original_file = record["file"]
    assert original_file == f"{package_id}.{original['version']}.nupkg"
    assert (directory / original_file).is_file()
    supplied_file = f"{package_id}.altered.{original['version']}.nupkg"
    assert not (directory / supplied_file).exists()
    old_record = json.dumps(record, separators=(",", ":")).encode("utf-8")
    assert original_bytes.count(old_record) == 1
    record["file"] = supplied_file
    new_record = json.dumps(record, separators=(",", ":")).encode("utf-8")
    updated_bytes = original_bytes.replace(old_record, new_record, 1)
    assert json.loads(updated_bytes) == original
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"package": package_id, "original_file": original_file,
                      "supplied_file": supplied_file, "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_manifest_file(Path(sys.argv[1]))
