"""Private, versioned transfer of the Vision training library."""
from __future__ import annotations

import argparse
from collections.abc import Iterable
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import tempfile
import uuid
from datetime import datetime, timezone
from zipfile import BadZipFile, ZIP_STORED, ZipFile


STATE = "training-transfer-v1/latest.json"
MANIFEST = "transfer.json"
SCHEMA = 7
BUFFER = 1024 * 1024
MAX_MANIFEST = 32 * BUFFER
HISTORY_LIMIT = 8
PORTABLE_MODEL = "Detector.portable"
CHECKPOINT = "Detector.pt"
NATIVE_MODELS = {"Detector.onnx", "Detector.mlpackage"}
MODEL_DOCUMENTS = {"training.json", "restore-point.json"}
LIVE_CAPTURES = "menu-stencil-live-v1/captures"
OBJECT_CATALOG = "object-catalog-v1.json"
SKILL_ACTORS = {
    f"bot-v1/skill-actors/{domain}/{skill}.json"
    for domain in ("gameplay", "hacker") for skill in ("traverse", "fight")
}
TREES = (
    "labeling-v1/examples", "training-v1/datasets", "training-v1/runs",
    "models-v1", "bot-v1/demonstrations", "bot-v1/models",
)
FILES = {
    "hud-stencil-v1.json",
    "labeling-v1/menu-stencil-positions.json",
    "training-v1/split-assignments.json",
    OBJECT_CATALOG,
}
FORBIDDEN = {"authored-ground.json", "path-connections.json", "audit-context.json"}
GYM_GROUND = "world-ground-lines-v2.json"
GYM_CONNECTIONS = "atlas-path-connections-v1.json"
GYM_WAYPOINTS = "atlas-waypoints-v1.json"
GYM_GEOMETRY = {GYM_GROUND, GYM_CONNECTIONS}
GYM_INPUTS = GYM_GEOMETRY | {GYM_WAYPOINTS}
WINDOWS_DEVICE = re.compile(r"(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)", re.IGNORECASE)
SHA = re.compile(r"[a-f0-9]{64}")
RUN_ID = r"[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}"
BOT_CHECKPOINT = re.compile(rf"bot-v1/models/(?:(?:gameplay|hacker)/)?(bot-{RUN_ID})/manifest\.json")
BOT_DATASET = re.compile(rf"bot-v1/training-runs/{RUN_ID}/dataset\.npz")
EXIT_GROUND = "exit-path-inputs/labels.json"
EXIT_CONNECTIONS = "exit-path-inputs/connections.json"
EXIT_RECEIPT = "exit-path-evidence/portable.json"
EXIT_PATH_FILES = (EXIT_GROUND, EXIT_CONNECTIONS, EXIT_RECEIPT)
EXIT_PATH_INPUT = re.compile(rf"(bot-v1/training-runs/{RUN_ID})/(?:{'|'.join(map(re.escape, EXIT_PATH_FILES))})")


def allowed(name: str) -> bool:
    if name in GYM_INPUTS:
        return True
    parts = name.split("/")
    if not all(
        part and not part.startswith(".") and not part.endswith((" ", "."))
        and not any(char in '<>:"\\|?*' or ord(char) < 32 for char in part)
        and not WINDOWS_DEVICE.match(part)
        and "atlas" not in part.casefold() and part.casefold() not in FORBIDDEN
        for part in parts
    ):
        return False
    if name.startswith(LIVE_CAPTURES + "/"):
        return len(parts) == 4 and (parts[-1] == "capture.json" or parts[-1].lower().endswith(".png"))
    return (name in FILES or name in SKILL_ACTORS or BOT_DATASET.fullmatch(name) is not None
            or EXIT_PATH_INPUT.fullmatch(name) is not None
            or any(name.startswith(tree + "/") for tree in TREES))


def model_scope(name: str) -> bool:
    return name.startswith(("training-v1/runs/", "models-v1/"))


def training_files(files: dict, *, includes_catalog: bool) -> dict:
    return {name: value for name, value in files.items()
            if name not in GYM_INPUTS and not EXIT_PATH_INPUT.fullmatch(name)
            and (includes_catalog or name != OBJECT_CATALOG)}


def scoped_files(files: dict, gym_inputs: set[str]) -> dict:
    return {name: value for name, value in files.items() if name not in GYM_INPUTS or name in gym_inputs}


def gym_scope(files: dict) -> set[str]:
    # An absent waypoint file preserves local pins. An empty list explicitly clears them.
    return GYM_GEOMETRY | ({GYM_WAYPOINTS} & files.keys()) if GYM_GROUND in files else set()


def document(data) -> bytes:
    return (json.dumps(data, sort_keys=True, separators=(",", ":"), ensure_ascii=False) + "\n").encode()


def read_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def json_file(path: Path, payload) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as stream:
        temporary = Path(stream.name)
        stream.write(document(payload))
    try:
        os.replace(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)


def registry_model_names(registry, select) -> bytes:
    for item in registry["objects"].values():
        for point in item["restorePoints"]:
            if point.get("checkpointFilename") == CHECKPOINT:
                point["modelFilename"] = select(point)
    return document(registry)


def model_metadata(payload, native_name: str, model_format: str) -> bytes:
    payload["modelFilename"] = native_name
    if "modelFormat" in payload:
        payload["modelFormat"] = model_format
    return document(payload)


def safe_location(root: Path, name: str) -> Path:
    current = root
    for part in name.split("/"):
        current = current / part
        if current.is_symlink() or getattr(current.lstat() if current.exists() else None,
                                          "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError(f"Transfer encountered a linked path: {name}")
    return current


def expert_datasets(names, read_document) -> dict[str, str]:
    """Resolve the dataset for each published bot, including a Gym winner's original training run."""
    datasets = {}
    for name in names:
        if not (checkpoint := BOT_CHECKPOINT.fullmatch(name)):
            continue
        folder = name.rsplit("/", 1)[0]
        receipt_name = f"{folder}/training-result.json"
        if receipt_name not in names or f"{folder}/model.zip" not in names:
            continue
        try:
            receipt = read_document(receipt_name)
            manifest = read_document(name)
        except ValueError:
            continue
        if (not isinstance(receipt, dict) or not isinstance(manifest, dict)
                or receipt.get("nativeParity") is not True or receipt.get("modelDirectory") != checkpoint[1]):
            continue
        evidence = manifest.get("gymEvidence") or {}
        if not isinstance(evidence, dict):
            continue
        base = evidence.get("base") or checkpoint[1]
        if not isinstance(base, str) or not re.fullmatch(rf"bot-{RUN_ID}", base):
            continue
        digest = manifest.get("datasetSHA256")
        if not isinstance(digest, str) or not SHA.fullmatch(digest):
            continue
        dataset = f"bot-v1/training-runs/{base.removeprefix('bot-')}/dataset.npz"
        if datasets.setdefault(dataset, digest) != digest:
            raise ValueError(f"Bot checkpoints disagree about the expert dataset for {base}.")
    return datasets


def validate_expert_datasets(archive: ZipFile, files: dict) -> None:
    datasets = [name for name in files if BOT_DATASET.fullmatch(name)]
    if not datasets:
        return

    def read_metadata(name):
        if archive.getinfo(name).file_size > MAX_MANIFEST:
            raise ValueError(f"Bot checkpoint metadata is too large: {name}.")
        return json.loads(archive.read(name))

    expected = expert_datasets(files, read_metadata)
    for name in datasets:
        if expected.get(name) != files[name]:
            raise ValueError(f"The expert dataset does not match a transferred verified bot checkpoint: {name}.")


def valid_gym_geometry(name, value):
    if not isinstance(value, dict):
        return False
    if name == GYM_GROUND:
        return (value.get("schemaVersion") == 2 and isinstance(value.get("lines"), list)
                and isinstance(value.get("seededScenes"), list))
    groups = (value.get("rooms"), value.get("scenes")) if {"rooms", "scenes"} & value.keys() else (value,)
    return all(isinstance(group, dict) and all(isinstance(items, list) for items in group.values())
               for group in groups)


def exit_path_identity(evidence):
    objective = evidence.get("objective") if isinstance(evidence, dict) else None
    if (not isinstance(objective, dict) or set(objective) != {"x", "y"}
            or not all(type(value) is int and abs(value) < sys.float_info.max
                       or type(value) is float and math.isfinite(value)
                       for value in objective.values())):
        raise ValueError("Invalid frozen Gym exit objective.")
    fingerprints = {key: evidence.get(key) for key in ("labelsSHA256", "connectionsSHA256")}
    if not all(isinstance(value, str) and SHA.fullmatch(value) for value in fingerprints.values()):
        raise ValueError("Invalid frozen Gym exit geometry fingerprints.")
    return {"objective": objective, **fingerprints}


def frozen_exit_inputs(root, dataset, digest):
    run = dataset.rsplit("/", 1)[0]
    ground, connections, receipt = (f"{run}/{name}" for name in EXIT_PATH_FILES)
    sources = {name: safe_location(root, name) for name in (ground, connections, receipt)}
    if not any(path.exists() for path in sources.values()):
        return {}
    if not all(sources[name].is_file() for name in (ground, connections)):
        raise ValueError(f"Frozen Gym exit geometry is incomplete for {run}.")
    sidecars = sorted(sources[receipt].parent.glob("*.json"))
    identity = None
    for sidecar in sidecars:
        path = safe_location(root, f"{run}/exit-path-evidence/{sidecar.name}")
        if path.stat().st_size > MAX_MANIFEST:
            raise ValueError(f"Frozen Gym exit evidence is too large for {run}.")
        evidence = read_json(path)
        current = exit_path_identity(evidence)
        if path == sources[receipt] and (evidence.get("schemaVersion") != 1 or evidence.get("datasetSHA256") != digest):
            raise ValueError(f"Frozen Gym exit evidence belongs to a different dataset for {run}.")
        if identity is not None and identity != current:
            raise ValueError(f"Frozen Gym exit evidence disagrees within {run}.")
        identity = current
    if identity is None:
        raise ValueError(f"Frozen Gym exit evidence is missing for {run}.")
    return {ground: sources[ground], connections: sources[connections],
            receipt: document({"schemaVersion": 1, "datasetSHA256": digest, **identity})}


def validate_frozen_exit_inputs(archive: ZipFile, files: dict) -> None:
    runs = {match[1] for name in files if (match := EXIT_PATH_INPUT.fullmatch(name))}
    for run in sorted(runs):
        ground, connections, receipt = (f"{run}/{name}" for name in EXIT_PATH_FILES)
        dataset = f"{run}/dataset.npz"
        if any(name not in files for name in (ground, connections, receipt, dataset, GYM_GROUND)):
            raise ValueError(f"Frozen Gym exit inputs require their expert dataset and both geometry files for {run}.")
        for name, kind in ((ground, GYM_GROUND), (connections, GYM_CONNECTIONS)):
            if archive.getinfo(name).file_size > MAX_MANIFEST or not valid_gym_geometry(kind, json.loads(archive.read(name))):
                raise ValueError(f"Invalid frozen Gym exit geometry: {name}.")
        if archive.getinfo(receipt).file_size > BUFFER:
            raise ValueError(f"Frozen Gym exit receipt is too large for {run}.")
        evidence = json.loads(archive.read(receipt))
        identity = exit_path_identity(evidence)
        if evidence != {"schemaVersion": 1, "datasetSHA256": files[dataset], **identity} or (
                identity["labelsSHA256"], identity["connectionsSHA256"]) != (files[ground], files[connections]):
            raise ValueError(f"Frozen Gym exit inputs do not match their expert dataset or geometry for {run}.")


def validate_gym_inputs(archive: ZipFile, files: dict) -> None:
    names = GYM_INPUTS.intersection(files)
    if names and GYM_GROUND not in names:
        raise ValueError("A Gym bundle needs its authored ground alongside the path connections and waypoints.")
    for name in sorted(names):
        limit = BUFFER if name == GYM_WAYPOINTS else MAX_MANIFEST
        if archive.getinfo(name).file_size > limit:
            raise ValueError(f"Gym input is too large: {name}.")
        value = json.loads(archive.read(name))
        if not (valid_waypoints(value) if name == GYM_WAYPOINTS else valid_gym_geometry(name, value)):
            raise ValueError(f"Invalid Gym input: {name}.")


def valid_waypoints(value) -> bool:
    if not isinstance(value, list):
        return False
    ids, numbers = set(), set()
    for point in value:
        if not isinstance(point, dict):
            return False
        identifier, scene, number, world = (point.get(field) for field in ("id", "scene", "number", "world"))
        if (not isinstance(identifier, str) or not re.fullmatch(RUN_ID, identifier.lower())
                or not isinstance(scene, str) or not scene.strip() or type(number) is not int or not 1 <= number <= 2**31 - 1
                or not isinstance(world, list) or len(world) != 2
                or any(type(coordinate) not in (int, float) or not -1_000_000 <= coordinate <= 1_000_000 for coordinate in world)):
            return False
        identifier = uuid.UUID(identifier)
        if identifier.int == 0 or identifier in ids or (scene, number) in numbers:
            return False
        ids.add(identifier)
        numbers.add((scene, number))
    return True


def object_catalog(data: bytes) -> bytes:
    if len(data) > BUFFER:
        raise ValueError("The custom object catalog is too large.")
    value = json.loads(data.decode("utf-8-sig"))
    if (not isinstance(value, dict) or type(value.get("schemaVersion")) is not int
            or value["schemaVersion"] != 1 or not isinstance(objects := value.get("objects"), list)):
        raise ValueError("Invalid custom object catalog.")
    identifiers = set()
    for item in objects:
        if not isinstance(item, dict):
            raise ValueError("Invalid custom object catalog entry.")
        identifier, name, group = (item.get(key) for key in ("identifier", "name", "group"))
        if (not isinstance(group, str) or group not in {"game", "enemies", "world"}
                or not isinstance(identifier, str) or not identifier.startswith(f"{group}.")
                or not identifier.removeprefix(f"{group}.") or identifier in identifiers
                or not isinstance(name, str) or not name.strip()):
            raise ValueError("Invalid or duplicate custom object catalog entry.")
        identifiers.add(identifier)
    return document({**value, "objects": sorted(objects, key=lambda item: item["identifier"])})


def snapshot(root: Path, gym_inputs: Iterable[str] = (), *, includes_catalog: bool = True,
             includes_exit_paths: bool = False) -> dict[str, Path | bytes]:
    result: dict[str, Path | bytes] = {}

    def visit(location: Path, name: str) -> None:
        if not allowed(name):
            return
        safe_location(root, name)
        portable_parent = model_scope(name) and (location.parent / CHECKPOINT).is_file()
        if portable_parent and location.name in NATIVE_MODELS:
            return
        if location.is_dir():
            for child in sorted(location.iterdir()):
                visit(child, f"{name}/{child.name}")
        elif location.is_file():
            if name == OBJECT_CATALOG:
                with location.open("rb") as stream:
                    result[name] = object_catalog(stream.read(BUFFER + 1))
            elif name == "models-v1/registry.json":
                result[name] = registry_model_names(read_json(location), lambda _: PORTABLE_MODEL)
            elif portable_parent and location.name in MODEL_DOCUMENTS:
                if location.name == "training.json" and (location.parent / "restore-point.json").is_file():
                    return  # Windows derives this inference receipt from the portable checkpoint.
                result[name] = model_metadata(read_json(location), PORTABLE_MODEL, "portable")
            else:
                result[name] = location

    for name in TREES:
        location = safe_location(root, name)
        if location.is_dir():
            for child in sorted(location.iterdir()):
                visit(child, f"{name}/{child.name}")
    captures = safe_location(root, LIVE_CAPTURES)
    if captures.is_dir():
        for directory in sorted(captures.iterdir()):
            if directory.name.startswith("."):
                continue
            folder = f"{LIVE_CAPTURES}/{directory.name}"
            if safe_location(root, folder).is_dir():
                for item in sorted(directory.iterdir()):
                    visit(item, f"{folder}/{item.name}")
    for name in sorted(FILES | SKILL_ACTORS):
        if name == OBJECT_CATALOG and not includes_catalog:
            continue
        visit(safe_location(root, name), name)
    for name, digest in expert_datasets(result, lambda name: read_json(result[name])).items():
        visit(safe_location(root, name), name)
        if includes_exit_paths and name in result:
            result.update(frozen_exit_inputs(root, name, digest))
    for name in sorted(gym_inputs):
        source = safe_location(root, name)
        if source.is_file():
            result[name] = source
        elif source.exists():
            raise ValueError(f"Expected a Gym input file at {name}.")
    validate_names(result)
    return result


def validate_names(names) -> None:
    seen = set()
    directories = {}
    for name in names:
        spelling = name.casefold()
        if not allowed(name) or spelling in seen:
            raise ValueError(f"Unsupported or duplicate bundle entry: {name}")
        seen.add(spelling)
        for prefix in prefixes(name):
            if directories.setdefault(prefix.casefold(), prefix) != prefix:
                raise ValueError(f"Directory names differ only by case: {prefix}")
    if any(prefix in seen for name in seen for prefix in prefixes(name)):
        raise ValueError("The bundle uses a file as a directory.")


def prefixes(name: str):
    while "/" in name:
        name = name.rsplit("/", 1)[0]
        yield name


def transfer_stream(source, destination=None) -> str:
    digest = hashlib.sha256()
    while block := source.read(BUFFER):
        digest.update(block)
        if destination is not None:
            destination.write(block)
    return digest.hexdigest()


def fingerprint(value: Path | bytes) -> str:
    if isinstance(value, bytes):
        return hashlib.sha256(value).hexdigest()
    with value.open("rb") as stream:
        return transfer_stream(stream)


def read_history(root: Path) -> list[dict]:
    path = safe_location(root, STATE)
    return read_json(path)["history"] if path.exists() else []


def remember(*records: dict) -> list[dict]:
    unique = {}
    for record in records:
        unique.setdefault(record["id"], record)
    return list(unique.values())[:HISTORY_LIMIT]


def export_library(root: Path, bundle: Path, *, include_gym_inputs: bool = False) -> str:
    if bundle.exists():
        raise ValueError("Choose a new filename for this version of your training library.")
    if bundle.is_relative_to(root):
        raise ValueError("Save the bundle outside the Vision data folder.")
    history = read_history(root)
    version = str(uuid.uuid4())
    contents = snapshot(root, GYM_INPUTS if include_gym_inputs else (), includes_exit_paths=include_gym_inputs)
    if include_gym_inputs and GYM_GROUND not in contents:
        raise ValueError("Add authored Atlas ground before exporting Gym training inputs.")
    gym_inputs = gym_scope(contents)
    parents = [{"id": record["id"], "files": {name: digest for name, digest in scoped_files(record["files"], gym_inputs).items()
                                            if not EXIT_PATH_INPUT.fullmatch(name)}} for record in history]
    files = {}
    modified = {}
    with tempfile.NamedTemporaryFile(dir=bundle.parent, delete=False) as stream:
        staged = Path(stream.name)
    try:
        with ZipFile(staged, "w", compression=ZIP_STORED, allowZip64=True) as archive:
            for name, source in contents.items():
                if isinstance(source, bytes):
                    archive.writestr(name, source)
                    files[name] = fingerprint(source)
                else:
                    with source.open("rb") as data, archive.open(name, "w", force_zip64=True) as entry:
                        before = os.fstat(data.fileno())
                        files[name] = transfer_stream(data, entry)
                        after = os.fstat(data.fileno())
                    if before.st_mtime_ns != after.st_mtime_ns or before.st_size != after.st_size:
                        raise ValueError(f"A file changed during the export: {name}")
                    modified[name] = before.st_mtime_ns
            validate_expert_datasets(archive, files)
            validate_gym_inputs(archive, files)
            validate_frozen_exit_inputs(archive, files)
            record = {"id": version, "files": files}
            if any(EXIT_PATH_INPUT.fullmatch(name) for name in files):
                schema = SCHEMA
            elif any(OBJECT_CATALOG in ancestor["files"] for ancestor in [record, *parents]):
                schema = 6
            elif include_gym_inputs:
                schema = 5 if GYM_WAYPOINTS in files else 4
            else:
                schema = 3 if any(BOT_DATASET.fullmatch(name) for ancestor in [record, *parents]
                                  for name in ancestor["files"]) else 2
            payload = document({"schemaVersion": schema, "snapshot": record, "parents": parents,
                                "modified": modified,
                                "createdAt": datetime.now(timezone.utc).isoformat()})
            while len(payload) > MAX_MANIFEST and parents:
                parents.pop()
                payload = document({"schemaVersion": schema, "snapshot": record, "parents": parents,
                                    "modified": modified,
                                    "createdAt": datetime.now(timezone.utc).isoformat()})
            if len(payload) > MAX_MANIFEST:
                raise ValueError("The training library contains too many files for this bundle format.")
            archive.writestr(MANIFEST, payload)
        if bundle.exists():
            raise ValueError("A file appeared at the selected export destination.")
        os.replace(staged, bundle)
        json_file(safe_location(root, STATE), {"history": remember(record, *history)})
    finally:
        staged.unlink(missing_ok=True)
    return f"Exported version {version[:8]} with {len(files)} files."


def verify_record(record: dict) -> None:
    uuid.UUID(record["id"])
    files = record["files"]
    if not isinstance(files, dict) or any(not isinstance(val, str) or not SHA.fullmatch(val)
                                          for val in files.values()):
        raise ValueError("Invalid bundle fingerprints.")
    validate_names(files)


def open_manifest(archive: ZipFile) -> dict:
    names = archive.namelist()
    if len(names) != len(set(names)) or archive.getinfo(MANIFEST).file_size > MAX_MANIFEST:
        raise ValueError("Invalid bundle directory.")
    header = json.loads(archive.read(MANIFEST))
    if header.get("schemaVersion") not in (1, 2, 3, 4, 5, 6, SCHEMA):
        raise ValueError("This training bundle requires a different version of Vision.")
    verify_record(header["snapshot"])
    if header["schemaVersion"] < 3 and any(BOT_DATASET.fullmatch(name) for name in header["snapshot"]["files"]):
        raise ValueError("Expert datasets require training bundle version 3.")
    if not isinstance(header["parents"], list) or len(header["parents"]) > HISTORY_LIMIT:
        raise ValueError("Invalid bundle version history.")
    for parent in header["parents"]:
        verify_record(parent)
    if header["schemaVersion"] < 4 and any(GYM_INPUTS.intersection(record["files"])
                                           for record in [header["snapshot"], *header["parents"]]):
        raise ValueError("Gym inputs require training bundle version 4.")
    if header["schemaVersion"] < 5 and any(GYM_WAYPOINTS in record["files"]
                                           for record in [header["snapshot"], *header["parents"]]):
        raise ValueError("Gym waypoints require training bundle version 5.")
    if header["schemaVersion"] < 6 and any(OBJECT_CATALOG in record["files"]
                                           for record in [header["snapshot"], *header["parents"]]):
        raise ValueError("Custom object catalogs require training bundle version 6.")
    if header["schemaVersion"] < 7 and any(EXIT_PATH_INPUT.fullmatch(name)
                                           for record in [header["snapshot"], *header["parents"]]
                                           for name in record["files"]):
        raise ValueError("Frozen Gym exit inputs require training bundle version 7.")
    if set(names) != set(header["snapshot"]["files"]) | {MANIFEST}:
        raise ValueError("The bundle contents do not match its manifest.")
    if not isinstance(header["modified"], dict) or any(
        name not in header["snapshot"]["files"] or type(value) is not int or not 0 <= value < 2**63
        for name, value in header["modified"].items()
    ):
        raise ValueError("Invalid file timestamps.")
    for entry in archive.infolist():
        kind = stat.S_IFMT(entry.external_attr >> 16)
        if entry.is_dir() or kind not in (0, stat.S_IFREG):
            raise ValueError("The bundle contains an unsupported file type.")
    validate_expert_datasets(archive, header["snapshot"]["files"])
    validate_gym_inputs(archive, header["snapshot"]["files"])
    validate_frozen_exit_inputs(archive, header["snapshot"]["files"])
    if OBJECT_CATALOG in header["snapshot"]["files"]:
        if archive.getinfo(OBJECT_CATALOG).file_size > BUFFER:
            raise ValueError("The custom object catalog is too large.")
        data = archive.read(OBJECT_CATALOG)
        if data != object_catalog(data):
            raise ValueError("The custom object catalog is not in canonical transfer format.")
    return header


def changes(base: dict, local: dict, incoming: dict, gym_base: dict) -> set[str]:
    apply = set()
    conflicts = []
    validate_names(set(base) | set(local) | set(incoming))
    for name in sorted((set(base) | set(incoming)) - GYM_INPUTS):
        old, here, there = base.get(name), local.get(name), incoming.get(name)
        if there == here or there == old:
            continue
        if here == old:
            apply.add(name)
        else:
            conflicts.append(name)
    if conflicts:
        examples = ", ".join(conflicts[:4])
        raise ValueError(f"{len(conflicts)} files changed on both machines: {examples}. "
                         "Your library was preserved. Use a bundle based on the last shared version.")
    if scope := gym_scope(incoming):
        old, here, there = ({name: files.get(name) for name in scope} for files in (gym_base, local, incoming))
        if here != there and old != there:
            # Paths and waypoint floors are authored against specific ground.
            matching_subset = old[GYM_GROUND] is None and all(
                here[name] is None or here[name] == there[name] for name in scope
            )
            if here != old and not matching_subset:
                inputs = "ground, path connections, or waypoints" if GYM_WAYPOINTS in scope else "ground or path connections"
                raise ValueError(f"The Gym {inputs} differ on both machines. "
                                 "Import into a separate Vision library to use this training setup.")
            apply.update(name for name in scope if here[name] != there[name])
    return apply


def stage_payload(archive: ZipFile, files: dict, modified: dict, apply: set[str],
                  stage: Path) -> dict[str, Path | None]:
    pending: dict[str, Path | None] = {name: None for name in apply if name not in files}
    for name, expected in files.items():
        with archive.open(name) as entry:
            if name in apply:
                path = stage / name
                path.parent.mkdir(parents=True, exist_ok=True)
                with path.open("xb") as destination:
                    checksum = transfer_stream(entry, destination)
                if name in modified:
                    os.utime(path, ns=(modified[name], modified[name]))
                pending[name] = path
            else:
                checksum = transfer_stream(entry)
        if checksum != expected:
            raise ValueError(f"Bundle checksum failed for {name}.")
    return pending


def materialize_models(root: Path, stage: Path, pending: dict, merged: dict, platform: str) -> None:
    native_name, model_format = ("Detector.mlpackage", "coreml") if platform == "mac" else ("Detector.onnx", "onnx")
    artifact_by_hash = {}
    for name in sorted(merged):
        if not model_scope(name) or name.rsplit("/", 1)[-1] not in MODEL_DOCUMENTS:
            continue
        receipt = pending.get(name, root / name)
        manifest = read_json(receipt)
        if manifest.get("checkpointFilename") != CHECKPOINT:
            continue
        checkpoint_name = f"{name.rsplit('/', 1)[0]}/{CHECKPOINT}"
        if checkpoint_name not in merged:
            raise ValueError(f"The saved detector checkpoint is missing for {name}.")
        target_name = f"{name.rsplit('/', 1)[0]}/{native_name}"
        target = safe_location(root, target_name)
        inference_receipt = f"{name.rsplit('/', 1)[0]}/training.json"
        wants_receipt = platform == "windows" and name.endswith("/restore-point.json") and (
            checkpoint_name in pending or not (root / inference_receipt).is_file()
        )
        if target_name not in pending and (checkpoint_name in pending or not target.exists() or wants_receipt):
            checkpoint_hash = merged[checkpoint_name]
            artifact = artifact_by_hash.get(checkpoint_hash)
            if artifact is None:
                from hkv_incremental_trainer import export_checkpoint
                cache = stage / "native" / checkpoint_hash
                cache.mkdir(parents=True)
                checkpoint = pending.get(checkpoint_name, root / checkpoint_name)
                artifact = export_checkpoint(checkpoint, cache, model_format)
                artifact_by_hash[checkpoint_hash] = artifact
            source, metadata = artifact
            destination = stage / target_name
            destination.parent.mkdir(parents=True, exist_ok=True)
            if source.is_dir():
                shutil.copytree(source, destination)
            else:
                shutil.copyfile(source, destination)
            pending[target_name] = destination
            if wants_receipt:
                result = stage / inference_receipt
                result.write_bytes(document(metadata))
                pending[inference_receipt] = result
        if manifest.get("modelFilename") != native_name:
            result = stage / name
            result.parent.mkdir(parents=True, exist_ok=True)
            result.write_bytes(model_metadata(manifest, native_name, model_format))
            pending[name] = result
    registry = "models-v1/registry.json"
    if pending.get(registry) is not None:
        saved = pending[registry]
        saved.write_bytes(registry_model_names(read_json(saved), lambda _: native_name))


def recover(root: Path, transaction: Path) -> None:
    journal = transaction / "journal.json"
    if journal.exists():
        for name, had_original in reversed(list(read_json(journal).items())):
            target = safe_location(root, name)
            backup = transaction / "before" / name
            if backup.exists() or not had_original:
                if target.is_dir():
                    shutil.rmtree(target)
                else:
                    target.unlink(missing_ok=True)
            if backup.exists():
                os.replace(backup, target)
    shutil.rmtree(transaction)


def publish(root: Path, transaction: Path, pending: dict, history: list[dict]) -> None:
    state = transaction / "new-state.json"
    state.write_bytes(document({"history": history}))
    pending[STATE] = state
    # Publish models and captures before their selection records.
    ordered = sorted(pending, key=lambda name: name == STATE or name.endswith(("registry.json", "active.json")))
    journal = {}
    for name in ordered:
        target = safe_location(root, name)
        target.parent.mkdir(parents=True, exist_ok=True)
        journal[name] = target.exists()
        (transaction / "before" / name).parent.mkdir(parents=True, exist_ok=True)
    json_file(transaction / "journal.json", journal)
    for name in ordered:
        target = safe_location(root, name)
        if journal[name]:
            os.replace(target, transaction / "before" / name)
        if pending[name] is not None:
            os.replace(pending[name], target)
    (transaction / "journal.json").unlink()


def import_library(root: Path, bundle: Path, platform: str) -> str:
    transaction = safe_location(root, "training-transfer-v1/pending")
    if transaction.exists():
        recover(root, transaction)
    stage = transaction / "incoming"
    stage.mkdir(parents=True)
    try:
        with ZipFile(bundle, "r") as archive:
            header = open_manifest(archive)
            incoming = header["snapshot"]
            gym_inputs = gym_scope(incoming["files"])
            includes_catalog = header["schemaVersion"] >= 6
            includes_exit_paths = any(EXIT_PATH_INPUT.fullmatch(name) for name in incoming["files"])
            local = {name: fingerprint(source)
                     for name, source in snapshot(root, gym_inputs, includes_catalog=includes_catalog,
                                                  includes_exit_paths=includes_exit_paths).items()}
            history = read_history(root)
            known = {record["id"]: record["files"] for record in history}
            ordinary = {key: training_files(files, includes_catalog=includes_catalog) for key, files in known.items()}
            received = [incoming, *header["parents"]]
            history_candidates = ((record["id"], training_files(record["files"], includes_catalog=includes_catalog))
                                  for record in received)
            # Older exporters have no way to share or delete the catalog.
            base = next((files for identifier, files in history_candidates if ordinary.get(identifier) == files), {})
            gym_base = next((record["files"] for record in received if GYM_GROUND in record["files"]
                             and record["id"] in known and scoped_files(known[record["id"]], GYM_GEOMETRY)
                             == scoped_files(record["files"], GYM_GEOMETRY)), {})
            if GYM_WAYPOINTS in gym_inputs:
                # A geometry-only bundle can be newer than the last shared waypoint set.
                waypoint_base = next((record["files"][GYM_WAYPOINTS] for record in received
                                      if GYM_WAYPOINTS in record["files"] and known.get(record["id"], {}).get(GYM_WAYPOINTS)
                                      == record["files"][GYM_WAYPOINTS]), None)
                gym_base = {**gym_base, GYM_WAYPOINTS: waypoint_base}
            if header["schemaVersion"] == 1:
                # An older exporter cannot express deletion of these files.
                base = {name: value for name, value in base.items()
                        if name not in SKILL_ACTORS and not name.startswith(LIVE_CAPTURES + "/")}
            # Expert datasets are immutable run inputs. A sender with only the
            # checkpoint, including a legacy transfer, cannot remove our copy.
            base = {name: value for name, value in base.items()
                    if not BOT_DATASET.fullmatch(name) or name in incoming["files"]}
            apply = changes(base, local, incoming["files"], gym_base)
            pending = stage_payload(archive, incoming["files"], header["modified"], apply, stage)
        merged = {name: checksum for name, checksum in local.items() if name not in apply}
        merged.update({name: incoming["files"][name] for name in apply if name in incoming["files"]})
        materialize_models(root, stage, pending, merged, platform)
        publish(root, transaction, pending, remember(incoming, *history, *header["parents"]))
    finally:
        recover(root, transaction)
    return f"Imported version {incoming['id'][:8]} with {len(apply)} file changes."


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("export", "import"))
    parser.add_argument("root", type=Path)
    parser.add_argument("bundle", type=Path)
    parser.add_argument("--platform", choices=("mac", "windows"), default="mac" if sys.platform == "darwin" else "windows")
    parser.add_argument("--include-gym-inputs", action="store_true",
                        help="When exporting, include authored Atlas ground and any path connections and waypoints.")
    args = parser.parse_args()
    if args.operation == "import" and args.include_gym_inputs:
        parser.error("--include-gym-inputs is only used when exporting a library.")
    root, bundle = args.root.resolve(), args.bundle.resolve()
    try:
        sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "BotPython"))
        from bot_training_ipc import exclusive_file_lock
        lock = safe_location(root, "training-transfer-v1/transfer.lock")
        lock.parent.mkdir(parents=True, exist_ok=True)
        with exclusive_file_lock(lock, wait=False):
            transaction = safe_location(root, "training-transfer-v1/pending")
            if transaction.exists():
                recover(root, transaction)
            message = (export_library(root, bundle, include_gym_inputs=args.include_gym_inputs) if args.operation == "export"
                       else import_library(root, bundle, args.platform))
    except (OSError, ValueError, RuntimeError, KeyError, ImportError, BadZipFile, TypeError, AttributeError) as error:
        print(f"Training library transfer failed. {error}", file=sys.stderr)
        raise SystemExit(1) from None
    print(message)


if __name__ == "__main__":
    main()
