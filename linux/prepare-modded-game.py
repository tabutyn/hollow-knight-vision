#!/usr/bin/env python3
"""Prepare a separate modded copy of a licensed native Hollow Knight installation."""

import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
from zipfile import BadZipFile, ZipFile


GAME = "hollow_knight.x86_64"
DATA = "hollow_knight_Data"
GAME_VERSION = "1.5.12620"
UNITY_VERSION = "6000.0.61f1"
LOADER_SHA256 = "785d87e8e38dace4ea5e2902dfc5d75109e5472f31bd1ca44c4c07361d7c3610"
RECEIVER = "HollowKnightVisionInputReceiver"
RECEIPT = "hkv-game-install.json"
TRANSIENT = shutil.ignore_patterns("unity.lock", "mono_crash.*")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def source_tree(selected):
    selected = selected.resolve(strict=True)
    if selected.is_file() and selected.name != GAME:
        raise ValueError(f"Choose {GAME}, its directory, or the installed GOG game directory.")
    root = selected.parent if selected.is_file() else selected
    if not (root / GAME).is_file() and (root / "game" / GAME).is_file():
        root /= "game"
    for required in (root / GAME, root / "UnityPlayer.so", root / DATA / "globalgamemanagers",
                     root / DATA / "Managed/Assembly-CSharp.dll"):
        if not required.is_file() or required.resolve() != required:
            raise ValueError(f"A complete native install needs a regular file at {required}.")
    with (root / GAME).open("rb") as executable:
        header = executable.read(20)
    if header[:6] != b"\x7fELF\x02\x01" or header[18:20] != b"\x3e\x00" or not os.access(root / GAME, os.X_OK):
        raise ValueError(f"Expected an executable Linux x86-64 Unity player at {root / GAME}.")
    with (root / DATA / "globalgamemanagers").open("rb") as metadata:
        info = metadata.read(16 * 1024 * 1024)
    if any(value.encode() + b"\0" not in info for value in ("Team Cherry", "Hollow Knight", GAME_VERSION, UNITY_VERSION)):
        raise ValueError(f"This installer needs Hollow Knight {GAME_VERSION} with Unity {UNITY_VERSION}.")
    managed = root / DATA / "Managed"
    if (managed / "MMHOOK_Assembly-CSharp.dll").exists() or (managed / "Mods").exists() or (root / RECEIPT).exists():
        raise ValueError("Choose a clean stock installation as the source for the modded copy.")
    return root


def loader_layout(archive):
    names = set(archive.namelist())
    required = {"Assembly-CSharp.dll", "MMHOOK_Assembly-CSharp.dll", "libunityscenerepacker.so"}
    if (not required.issubset(names) or len(names) != len(archive.infolist())
            or any("/" in name or "\\" in name or name.startswith(".") for name in names)):
        raise ValueError("The Modding API archive does not match the Linux release layout.")
    return sorted(name for name in names if Path(name).suffix in {".dll", ".so", ".xml"})


def verify_copy_root(root):
    snapshot = {}
    for name in root.rglob("*"):
        if TRANSIENT(name.parent, [name.name]):
            continue
        stamp = name.lstat()
        relative = name.relative_to(root)
        if stat.S_ISLNK(stamp.st_mode):
            link = name.readlink()
            if link.is_absolute() or not name.resolve(strict=True).is_relative_to(root):
                raise ValueError(f"The game contains a link outside its installation: {relative}.")
            snapshot[relative] = link
        elif stat.S_ISREG(stamp.st_mode):
            snapshot[relative] = (stamp.st_dev, stamp.st_ino, stamp.st_size, stamp.st_mtime_ns)
        elif not stat.S_ISDIR(stamp.st_mode):
            raise ValueError(f"The game contains an unsupported file: {relative}.")
    return snapshot


def receiver_source():
    scripts = Path(__file__).resolve().parent
    packaged = scripts / "receiver-source"
    return packaged if packaged.is_dir() else scripts.parent / "macos/hollow-knight-input-receiver/src"


def build_receiver(work, managed, dotnet):
    source = receiver_source()
    project = work / "receiver"
    project.mkdir()
    for pattern in ("*.cs", "*.csproj"):
        for file in source.glob(pattern):
            shutil.copyfile(file, project / file.name)
    output = work / "receiver-build"
    result = subprocess.run([dotnet, "build", project / f"{RECEIVER}.csproj", "-c", "Release", "-o", output,
                             f"-p:HK_MANAGED_DIR={managed}", f"-p:HK_LOADER_DIR={managed}"],
                            stdin=subprocess.DEVNULL, capture_output=True, text=True)
    if result.returncode:
        lines = (result.stdout + "\n" + result.stderr).strip().splitlines()
        raise ValueError("Receiver build failed. " + "\n".join(lines[-12:]))
    assembly = output / f"{RECEIVER}.dll"
    with assembly.open("rb") as stream:
        if stream.read(2) != b"MZ":
            raise ValueError("The receiver build did not produce a .NET assembly.")
    return assembly


def prepare(source, destination, loader, install, dotnet):
    root = source_tree(source)
    parent = destination.parent.resolve()
    destination = parent / destination.name
    if (destination.exists() or destination.is_symlink() or destination.is_relative_to(root)
            or root.is_relative_to(destination)):
        raise ValueError("Choose a new directory outside the source game installation.")
    if not loader.is_file():
        raise ValueError(f"Choose the official Modding API v78 Linux ZIP. Missing file: {loader}.")
    with loader.open("rb") as stream:
        loader_data = stream.read(8 * 1024 * 1024)
    if len(loader_data) == 8 * 1024 * 1024 or hashlib.sha256(loader_data).hexdigest() != LOADER_SHA256:
        raise ValueError("The archive does not match the published Modding API v78 Linux checksum.")
    source_snapshot = verify_copy_root(root)
    with ZipFile(io.BytesIO(loader_data)) as archive:
        files = loader_layout(archive)
        steam_source = ((root.parent.parent / "appmanifest_367520.acf").is_file()
                        and root.parent.parent.name == "steamapps" and root.parent.name == "common")
        report = {"source": str(root / GAME), "game": str(destination / GAME), "gameVersion": GAME_VERSION,
                  "unityVersion": UNITY_VERSION, "steamLibrarySource": steam_source, "loaderSHA256": LOADER_SHA256,
                  "loaderFiles": files, "installed": False}
        if not install:
            return report

        parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=parent, prefix=".hkv-game-") as temporary:
            work = Path(temporary)
            game = work / "game"
            shutil.copytree(root, game, symlinks=True, ignore=TRANSIENT)
            if verify_copy_root(root) != source_snapshot:
                raise ValueError("The source game changed during the copy. Wait for any game update to finish.")
            source_tree(game)
            managed = game / DATA / "Managed"
            managed.chmod(managed.stat().st_mode | stat.S_IWUSR)
            for name in files:
                target = managed / name
                target.unlink(missing_ok=True)
                with archive.open(name) as payload, target.open("xb") as output:
                    shutil.copyfileobj(payload, output)
            assembly = build_receiver(work, managed, dotnet)
            receiver = managed / "Mods" / RECEIVER / assembly.name
            receiver.parent.mkdir(parents=True)
            shutil.copyfile(assembly, receiver)
            report.update(installed=True, receiverSHA256=digest(receiver))
            (game / RECEIPT).write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
            subprocess.run(["mv", "-T", "-n", "--", game, destination], check=True)
            if game.exists():
                raise ValueError("The destination appeared while preparing the modded copy.")
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, type=Path, help="Existing licensed, unmodified Linux installation")
    parser.add_argument("--destination", required=True, type=Path, help="Directory for the new modded copy")
    parser.add_argument("--loader", required=True, type=Path, help="Official Modding API v78 Linux ZIP")
    parser.add_argument("--install", action="store_true", help="Build the receiver and publish the new copy")
    args = parser.parse_args()
    try:
        result = prepare(args.source.expanduser(), args.destination.expanduser().absolute(), args.loader.expanduser(),
                         args.install, os.environ.get("DOTNET", "dotnet"))
    except (OSError, ValueError, RuntimeError, BadZipFile, subprocess.CalledProcessError) as error:
        print(f"Could not prepare Hollow Knight. {error}", file=sys.stderr)
        return 1
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
