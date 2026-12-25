import json
from pathlib import Path
import re
import sys


def change_manifest_package_version(directory):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    manifest = json.loads(original_bytes)
    assert manifest["attempt"] == 1 and len(manifest["packages"]) == 54
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", manifest["ref"])
    package_id = "SnowyRiver.WPF.Prism.JsonConfigs"
    [record] = [item for item in manifest["packages"] if item["id"] == package_id]
    original_version = record["version"]
    assert original_version == manifest["version"]
    assert record["file"] == f"{package_id}.{original_version}.nupkg"
    assert (directory / record["file"]).is_file()
    original_record = json.dumps(record, separators=(",", ":")).encode("utf-8")
    assert original_bytes.count(original_record) == 1
    supplied_version = f"{original_version}.altered"
    record["version"] = supplied_version
    updated_record = json.dumps(record, separators=(",", ":")).encode("utf-8")
    updated_bytes = original_bytes.replace(original_record, updated_record, 1)
    assert json.loads(updated_bytes) == manifest and manifest["version"] == original_version
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"package": package_id, "original_version": original_version,
                      "supplied_version": supplied_version, "packages": len(manifest["packages"])}))


if __name__ == "__main__":
    change_manifest_package_version(Path(sys.argv[1]))
