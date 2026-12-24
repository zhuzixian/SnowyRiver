import json
from pathlib import Path
import re
import sys


def change_version(directory, original_version):
    manifest_path = directory / "nuget-release-manifest.json"
    original_bytes = manifest_path.read_bytes()
    original = json.loads(original_bytes)
    assert original["version"] == original_version and len(original["packages"]) == 54
    assert all(package["version"] == original_version for package in original["packages"])
    header, delimiter, packages = original_bytes.partition(b',"packages":')
    assert delimiter
    new_version = original_version + ".manifest-test"
    field = rb'("version"\s*:\s*")' + re.escape(original_version.encode("ascii")) + rb'(")'
    new_header, replacements = re.subn(
        field, lambda match: match[1] + new_version.encode("ascii") + match[2], header
    )
    assert replacements == 1
    changed_bytes = new_header + delimiter + packages
    changed = json.loads(changed_bytes)
    assert changed == (original | {"version": new_version})
    manifest_path.write_bytes(changed_bytes)
    print(json.dumps({"original_version": original_version, "supplied_version": new_version,
                      "packages": len(original["packages"])}))


if __name__ == "__main__":
    change_version(Path(sys.argv[1]), sys.argv[2])
