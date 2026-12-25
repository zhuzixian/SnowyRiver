import json
from pathlib import Path
import re
import sys


def change_manifest_id(directory):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    manifest = json.loads(original_bytes)
    assert manifest["attempt"] == 1 and len(manifest["packages"]) == 54
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", manifest["ref"])
    original_id = "SnowyRiver.WPF.Prism.JsonConfigs"
    supplied_id = f"{original_id}.Altered"
    [record] = [item for item in manifest["packages"] if item["id"] == original_id]
    assert all(item["id"].casefold() != supplied_id.casefold() for item in manifest["packages"])
    assert record["file"] == f"{original_id}.{manifest['version']}.nupkg"
    assert (directory / record["file"]).is_file()
    original_record = json.dumps(record, separators=(",", ":")).encode("utf-8")
    assert original_bytes.count(original_record) == 1
    record["id"] = supplied_id
    updated_record = json.dumps(record, separators=(",", ":")).encode("utf-8")
    updated_bytes = original_bytes.replace(original_record, updated_record, 1)
    assert json.loads(updated_bytes) == manifest
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"original_id": original_id, "supplied_id": supplied_id, "packages": len(manifest["packages"])}))


if __name__ == "__main__":
    change_manifest_id(Path(sys.argv[1]))
