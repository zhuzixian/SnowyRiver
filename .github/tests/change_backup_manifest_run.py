import json
from pathlib import Path
import re
import sys


def change_run(directory, original_run):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert original["run"] == original_run and len(original["packages"]) == 54
    new_run = str(int(original_run) + 1)
    original_id = re.escape(original_run.encode("ascii"))
    field = rb'("run"\s*:\s*")' + original_id + rb'(")'
    changed_bytes, replacements = re.subn(
        field, lambda match: match[1] + new_run.encode("ascii") + match[2], original_bytes
    )
    assert replacements == 1
    changed = json.loads(changed_bytes)
    assert changed == (original | {"run": new_run})
    manifest_path.write_bytes(changed_bytes)
    print(json.dumps({"original_run": original_run, "supplied_run": new_run, "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_run(Path(sys.argv[1]), sys.argv[2])
