import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import xml.etree.ElementTree as ET


def sha_file(path, algorithm):
    with path.open("rb") as file:
        return hashlib.file_digest(file, algorithm).digest()


def dependency_manifest():
    source = Path("src")
    solution = ET.parse(source / "SnowyRiver.slnx")
    packages_folder = Path(os.environ["NUGET_PACKAGES"])
    projects = {}
    packages = {}
    for project in solution.iter("Project"):
        name = project.attrib["Path"]
        assets = json.loads((source / name).with_name("obj").joinpath("project.assets.json").read_text(encoding="utf-8-sig"))
        projects[name] = assets["targets"]
        for identity, library in assets["libraries"].items():
            if library["type"] != "package":
                continue
            expected = library["sha512"].removeprefix("sha512-")
            package_path = packages_folder / library["path"]
            archive = package_path / (identity.lower().replace("/", ".") + ".nupkg")
            if identity not in packages:
                raw_sha = base64.b64encode(sha_file(archive, "sha512")).decode("ascii")
                if raw_sha != archive.with_suffix(".nupkg.sha512").read_text(encoding="utf-8-sig").strip():
                    raise ValueError(f"Package {identity} differs from its archive SHA-512 sidecar")
                metadata = json.loads((package_path / ".nupkg.metadata").read_text(encoding="utf-8-sig"))
                files = hashlib.sha256()
                for file in sorted(package_path.rglob("*")):
                    if file.is_file() and file != archive and file.name != ".nupkg.metadata":
                        files.update(file.relative_to(package_path).as_posix().encode("utf-8") + b"\0")
                        files.update(sha_file(file, "sha256"))
                packages[identity] = {"archive_sha512": raw_sha, "content_sha512": metadata["contentHash"],
                                      "files_sha256": files.hexdigest()}
            # NuGet uses the content hash in the dependency graph, apart from the signed archive hash.
            if packages[identity]["content_sha512"] != expected:
                raise ValueError(f"Package {identity} differs from its NuGet assets SHA-512 in {name}")
    if len(projects) != 74 or not packages:
        raise ValueError(f"Unexpected dependency manifest for {len(projects)} projects and {len(packages)} packages")
    return {"projects": projects, "packages": packages}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("seed", "cold", "warm", "changed"))
    args = parser.parse_args()
    manifest = dependency_manifest()
    scratch = Path(os.environ["RUNNER_TEMP"])
    evidence = scratch / "dependency-manifest.json"
    contents = json.dumps(manifest, sort_keys=True, separators=(",", ":"))
    evidence.write_text(contents, encoding="utf-8")
    if args.mode != "seed":
        baseline = json.loads((scratch / "dependency-baseline" / evidence.name).read_text(encoding="utf-8"))
        if args.mode == "changed":
            old = "FluentValidation/12.2.0"
            new = "FluentValidation/12.1.1"
            if old not in baseline["packages"] or new not in manifest["packages"] or old in manifest["packages"]:
                raise ValueError("The changed dependency did not replace FluentValidation 12.2.0 with 12.1.1")
            if baseline["projects"] == manifest["projects"]:
                raise ValueError("The changed dependency left the same NuGet dependency graph")
            for package in manifest["packages"].keys() & baseline["packages"].keys():
                if manifest["packages"][package] != baseline["packages"][package]:
                    raise ValueError(f"Unchanged package {package} differs from the baseline")
            print("DEPENDENCY_CHANGE FluentValidation/12.2.0 -> FluentValidation/12.1.1")
        elif baseline != manifest:
            raise ValueError("The restored dependency graph or package contents differ from the baseline")
    digest = hashlib.sha256(contents.encode("utf-8")).hexdigest()
    print(f"DEPENDENCY_MANIFEST {args.mode} {len(manifest['projects'])} projects "
          f"{len(manifest['packages'])} packages SHA-256 {digest}")


if __name__ == "__main__":
    main()
