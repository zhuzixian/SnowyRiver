import json
from pathlib import Path
import re
import sys


def change_ref(directory, original_ref):
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", original_ref)
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert original["ref"] == original_ref and len(original["packages"]) == 54
    supplied_ref = original_ref + ".manifest-test"
    field = rb'("ref"\s*:\s*")' + re.escape(original_ref.encode("ascii")) + rb'(")'
    updated_bytes, replacements = re.subn(
        field, lambda match: match[1] + supplied_ref.encode("ascii") + match[2], original_bytes
    )
    assert replacements == 1
    assert json.loads(updated_bytes) == (original | {"ref": supplied_ref})
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"original_ref": original_ref, "supplied_ref": supplied_ref,
                      "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_ref(Path(sys.argv[1]), sys.argv[2])
