import json
from pathlib import Path
import re
import sys


def change_repository(directory, original_repository):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert original_repository == "zhuzixian/SnowyRiver"
    assert original["repository"] == original_repository and len(original["packages"]) == 54
    assert re.fullmatch(r"refs/tags/v0\.0\.0-recovery-e2e\.\d+\.fifth409", original["ref"])
    supplied_repository = original_repository + "-manifest-test"
    field = rb'("repository"\s*:\s*")' + re.escape(original_repository.encode("ascii")) + rb'(")'
    updated_bytes, replacements = re.subn(
        field, lambda match: match[1] + supplied_repository.encode("ascii") + match[2], original_bytes
    )
    assert replacements == 1
    assert json.loads(updated_bytes) == (original | {"repository": supplied_repository})
    manifest_path.write_bytes(updated_bytes)
    print(json.dumps({"original_repository": original_repository, "supplied_repository": supplied_repository,
                      "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_repository(Path(sys.argv[1]), sys.argv[2])
