import shutil
import sys
from pathlib import Path
from zipfile import ZipFile

root = Path(sys.argv[1])
original = root / "original"
for folder, predicate, before, after in [
    ("wrong-sha", lambda name: name == "content/receipt.txt", b"packed", b"edited"),
    ("wrong-version", lambda name: name.endswith(".nuspec"), b">1.0.0<", b">1.0.1<"),
]:
    destination = root / folder
    destination.mkdir()
    for source in original.glob("*.nupkg"):
        target = destination / source.name
        if ".resumetest.b." not in source.name:
            shutil.copy2(source, target)
            continue
        changes = 0
        with ZipFile(source) as archive, ZipFile(target, "w") as changed:
            for entry in archive.infolist():
                data = archive.read(entry)
                if predicate(entry.filename):
                    assert data.count(before) == 1, entry.filename
                    data = data.replace(before, after)
                    changes += 1
                changed.writestr(entry, data)
        assert changes == 1 and source.stat().st_size == target.stat().st_size
