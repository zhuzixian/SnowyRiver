import json
from pathlib import Path
import re
import sys


def change_schema(directory):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert type(original["schema"]) is int and original["schema"] == 1
    assert len(original["packages"]) == 54
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", original["ref"])
    field = rb'("schema"\s*:\s*)1(?=\s*[,}])'
    updated_bytes, replacements = re.subn(field, lambda match: match[1] + b"2", original_bytes)
    assert replacements == 1
    assert json.loads(updated_bytes) == (original | {"schema": 2})
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"original_schema": 1, "supplied_schema": 2,
                      "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_schema(Path(sys.argv[1]))
