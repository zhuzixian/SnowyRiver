import json
from pathlib import Path
import re
import sys


def change_attempt(directory):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert type(original["attempt"]) is int and original["attempt"] == 1
    assert len(original["packages"]) == 54
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", original["ref"])
    field = rb'("attempt"\s*:\s*)1(?=\s*[,}])'
    updated_bytes, replacements = re.subn(field, lambda match: match[1] + b"2", original_bytes)
    assert replacements == 1
    assert json.loads(updated_bytes) == (original | {"attempt": 2})
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"original_attempt": 1, "supplied_attempt": 2,
                      "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_attempt(Path(sys.argv[1]))
