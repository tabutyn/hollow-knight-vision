"""Identify the staged Linux package and the revision it was built from."""

import hashlib
import json
from pathlib import Path
import subprocess
import sys


def write_build_info(source, package, runtime):
    digest = hashlib.sha256()
    for path in sorted(package.rglob("*")):
        if not path.is_file() or path.name == "runtime-build-info.json":
            continue
        digest.update(path.relative_to(package).as_posix().encode("utf-8") + b"\0")
        content = hashlib.sha256()
        with path.open("rb") as stream:
            for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                content.update(chunk)
        digest.update(content.digest())

    info = {"visionBuildSHA256": digest.hexdigest(), "runtimeIdentifier": runtime}
    try:
        revision = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=source, stderr=subprocess.DEVNULL, text=True
        ).strip()
    except (FileNotFoundError, subprocess.CalledProcessError):
        revision = ""
    if revision:
        info["gitRevision"] = revision
    (package / "runtime-build-info.json").write_text(json.dumps(info, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    write_build_info(Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3])
