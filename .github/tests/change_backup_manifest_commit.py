import json
from pathlib import Path
import re
import sys


def change_commit(directory, original_commit, supplied_commit):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert original["commit"] == original_commit and len(original["packages"]) == 54
    assert supplied_commit != original_commit and re.fullmatch(r"[0-9a-f]{40}", supplied_commit)
    field = rb'("commit"\s*:\s*")' + re.escape(original_commit.encode("ascii")) + rb'(")'
    updated_bytes, replacements = re.subn(
        field, lambda match: match[1] + supplied_commit.encode("ascii") + match[2], original_bytes
    )
    assert replacements == 1
    assert json.loads(updated_bytes) == (original | {"commit": supplied_commit})
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"original_commit": original_commit, "supplied_commit": supplied_commit,
                      "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_commit(Path(sys.argv[1]), sys.argv[2], sys.argv[3])
