#!/usr/bin/env python3
"""Audit Linux Vision, with an optional real no-save Gym worker check."""

import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess


WORKFLOWS = (
    "--auto-navigate-gameplay", "--label-capture", "--label-export", "--infer-once",
    "--record-atlas", "--record-visual-route", "--build-route-world",
    "--optimize-world", "--replay-input-path",
)
DOMAINS = ("gameplay", "hacker")
MOD_FILES = {
    "Modding API loader": "MMHOOK_Assembly-CSharp.dll",
    "Modding API native library": "libunityscenerepacker.so",
    "Vision input receiver": "Mods/HollowKnightVisionInputReceiver/HollowKnightVisionInputReceiver.dll",
}


def require_file(path, *, executable=False):
    if not path.is_file() or (executable and not os.access(path, os.X_OK)):
        raise ValueError(f"Missing {'executable' if executable else 'file'}: {path}")
    return path


def run(*arguments, timeout=55, structured_failure=False):
    result = subprocess.run(arguments, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=timeout)
    if result.returncode and not (structured_failure and result.returncode == 1 and result.stdout.strip()):
        lines = (result.stderr.strip() or result.stdout.strip()).splitlines()
        raise ValueError("\n".join(lines[-5:]) or f"{Path(arguments[0]).name} exited with code {result.returncode}.")
    return result.stdout


def probe_json(*arguments, timeout=55, structured_failure=False):
    response = json.loads(run(*arguments, timeout=timeout, structured_failure=structured_failure))
    if not isinstance(response, dict):
        raise ValueError(f"{Path(arguments[0]).name} returned an invalid check result.")
    return response


def workflow_surface(vision):
    advertised = run(vision, "--help")
    missing = [flag for flag in WORKFLOWS if flag not in advertised]
    if missing:
        raise ValueError("Published host is missing " + ", ".join(missing))
    return list(WORKFLOWS)


def detector_probe(vision, model):
    result = probe_json(vision, "--model-probe", model)
    if result.get("inferenceRan") is not True:
        raise ValueError("The installed host did not complete ONNX inference.")
    return {key: result[key] for key in ("model", "backend", "trainedClassIdentifiers")}


def trainer_probe(python, packages, *, cpu_only=False):
    require_file(python, executable=True)
    imports = ", ".join(packages)
    versions = ", ".join(f"\"{name}\": {name}.__version__" for name in packages)
    result = probe_json(python, "-B", "-c",
                        f"import json, {imports}\n"
                        f"print(json.dumps({{{versions}, 'cudaBuild': torch.version.cuda, "
                        "'rocmBuild': torch.version.hip}))")
    if cpu_only and (result["cudaBuild"] is not None or result["rocmBuild"] is not None):
        raise ValueError(f"The detector environment needs the CPU PyTorch build: {python}")
    return result


def bot_trainer_probe(python, script):
    require_file(python, executable=True)
    require_file(script)
    return {"python": str(python), **probe_json(python, "-B", script)}


def installed_mod(path, reference):
    require_file(path)
    if path.stat().st_size == 0:
        raise ValueError(f"Installed file is empty: {path}")
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    if reference is not None:
        expected = hashlib.sha256(require_file(reference).read_bytes()).hexdigest()
        if digest != expected:
            raise ValueError(f"The installed file {path} differs from {reference}.")
    return {"path": str(path), "sha256": digest}


def game_installation(game):
    if game is None:
        raise ValueError("Pass --game with the native modded Hollow Knight executable or installation directory.")
    require_file(game, executable=True)
    if game.name != "hollow_knight.x86_64":
        raise ValueError(f"Expected the native Hollow Knight executable: {game}")
    require_file(game.parent / "UnityPlayer.so")
    require_file(game.parent / "hollow_knight_Data/Managed/Assembly-CSharp.dll")
    return game


def gym_readiness(args, package, python, game, domain):
    trainer = package / "training/BotPython/train_hacker_gym.py"
    require_file(trainer)
    mode = "--check-worker" if args.live else "--check-ready"
    command = [python, "-B", trainer, "--vision", args.vision, "--support", args.support,
               "--domain", domain, mode, "--game", game or args.support / "hollow_knight.x86_64"]
    if args.standalone:
        command.append("--standalone")
    if domain == "gameplay":
        if args.knight_localizer:
            command.extend(["--knight-localizer", args.knight_localizer])
        if args.mesa_software:
            command.append("--mesa-software")
    result = probe_json(*command, timeout=140 if args.live else 55, structured_failure=args.live)
    if args.live:
        worker = result.get("worker")
        if not isinstance(worker, dict) or type(worker.get("ok")) is not bool or type(worker.get("gameLaunched")) is not bool:
            raise ValueError("The live Gym check returned an invalid worker report.")
    return result


def gym_library_readiness(args, package, python, domain):
    trainer = require_file(package / "training/BotPython/train_hacker_gym.py")
    result = probe_json(python, "-B", trainer, "--vision", args.vision, "--support", args.support,
                        "--domain", domain, "--check-library")
    if result.get("domain") != domain or result.get("gameLaunched") is not False:
        raise ValueError("The Gym trainer did not return a result for the requested library")
    return result


def audit(args):
    package = args.vision.parent
    model = args.model_run or package / "models/shared-object-model"
    detector = args.runtime / "detector/bin/python"
    selected = args.runtime / "bot-active"
    bot = (selected.resolve() if selected.is_symlink() and (selected / "bin/python").is_file()
           else args.runtime / "bot") / "bin/python"
    checks = []

    def add(name, probe, *arguments):
        try:
            detail = probe(*arguments)
            ok = detail["worker"]["ok"] if probe is gym_readiness and args.live else True
            checks.append({"name": name, "ok": ok, "detail": str(detail) if isinstance(detail, Path) else detail})
        except (KeyError, OSError, ValueError, subprocess.TimeoutExpired) as error:
            checks.append({"name": name, "ok": False, "detail": str(error)})

    add("published host", lambda: require_file(args.vision, executable=True))
    add("published desktop", lambda: require_file(package / "hollow-knight-vision-desktop", executable=True))
    add("published workflow surface", workflow_surface, args.vision)
    add("ONNX inference", detector_probe, args.vision, model)
    add("detector Python", lambda: trainer_probe(detector, ("torch", "torchvision", "onnx"), cpu_only=True))
    add("bot Python", bot_trainer_probe, bot, package / "training/probe-bot-runtime.py")
    if args.library_only:
        for domain in DOMAINS:
            add(f"{domain} Gym library", gym_library_readiness, args, package, bot, domain)
    elif not args.offline_only:
        game = args.game
        if game is not None and game.is_dir():
            game = game / "hollow_knight.x86_64"
        add("modded game installation", game_installation, game)
        if game is not None:
            managed = game.parent / "hollow_knight_Data/Managed"
            references = {"Modding API loader": args.loader_reference, "Vision input receiver": args.receiver_reference}
            for name, file in MOD_FILES.items():
                add(name, installed_mod, managed / file, references.get(name))
        add("Gym authored inputs", probe_json, args.vision, "--gym-authored-inputs", args.support)
        for domain in DOMAINS:
            if game is not None:
                command = [args.vision, "--gym-runtime-info", domain, game, args.support]
                if domain == "gameplay" and args.knight_localizer:
                    command.extend(["-", args.knight_localizer])
                add(f"{domain} runtime identity", probe_json, *command)
            add(f"{domain} Gym {'worker' if args.live else 'inputs'}", gym_readiness, args, package, bot, game, domain)
    launches = [check["detail"]["worker"]["gameLaunched"] if isinstance(check["detail"], dict) else None
                for check in checks if check["name"].endswith("Gym worker")]
    launched = True if True in launches else None if None in launches else False
    mode = ("gym-worker-readiness" if args.live else "offline-runtime-readiness" if args.offline_only
            else "gym-library-readiness" if args.library_only else "gym-input-readiness")
    return {"schemaVersion": 1, "mode": mode, "checkedAt": datetime.now(timezone.utc).isoformat(), "gameLaunched": launched,
            "ok": all(check["ok"] for check in checks), "checks": checks}


def main():
    root = Path(os.environ.get("XDG_DATA_HOME", ""))
    if not root.is_absolute():
        root = Path.home() / ".local/share"
    default_support = root / "HollowKnightVision"
    adjacent = Path(__file__).resolve().with_name("hollow-knight-vision")
    vision = adjacent if adjacent.exists() else Path(shutil.which("hollow-knight-vision") or adjacent)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--vision", type=Path, default=vision, help="Path to a published Linux host")
    parser.add_argument("--support", type=Path, default=default_support, help="Vision library directory")
    parser.add_argument("--runtime", type=Path,
                        help="Override the installed training runtime (also configurable with HKV_TRAINING_ENV)")
    parser.add_argument("--model-run", type=Path, help="ONNX detector run for the inference check")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--offline-only", action="store_true", help="Check the offline runtimes without checking Gym inputs")
    mode.add_argument("--library-only", action="store_true", help="Check both Gym libraries without a game installation")
    mode.add_argument("--live", action="store_true", help="Exercise both Gym domains in private no-save game workers")
    parser.add_argument("--game", type=Path, help="Native modded executable or installation directory")
    parser.add_argument("--standalone", action="store_true", help="Report the requested standalone launch mode for Gym")
    parser.add_argument("--loader-reference", type=Path, help="Compare the installed loader to this build")
    parser.add_argument("--receiver-reference", type=Path, help="Compare the installed receiver to this build")
    parser.add_argument("--knight-localizer", type=Path, help="Optional Gameplay Knight localizer for Gym")
    parser.add_argument("--mesa-software", action="store_true", help="Use Mesa software rendering for the live Gameplay check")
    args = parser.parse_args()
    if args.live and args.game is None:
        parser.error("--live requires --game")
    args.runtime = args.runtime or Path(os.environ.get("HKV_TRAINING_ENV") or default_support / "training-v1/runtime/linux")
    for name, path in vars(args).items():
        if isinstance(path, Path):
            setattr(args, name, path.expanduser().resolve())
    report = audit(args)
    print(json.dumps(report, indent=2))
    return 0 if report["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
