"""Compare one full-width and one compact PPO branch on private King's Pass starts."""
import argparse
import hashlib
import json
from pathlib import Path
from pickle import UnpicklingError
import subprocess
import sys
import time
from zipfile import BadZipFile

import torch
from stable_baselines3 import PPO

from bot_policy_inputs import policy_columns
from bot_projected_ppo import warm_start
from bot_training_device import add_device_argument, training_device
from bot_training_ipc import exclusive_file_lock
from evaluate_bot_checkpoints import RuntimeActor
from export_bot_policy import export_policy, load_policy_tensors, verify_actor_tensors, write_parity_fixture
from hacker_gym import HackerGym, add_gameplay_arguments, linux_gameplay_renderer
from hkv_bot_dataset import ACTION_SIZES, HISTORY_LENGTH, SCHEMAS
from train_hacker_gym import SUPPORT, USES_MANAGED_VISION_HOST, VISION, gym_checkpoint_path, managed_gym_identity


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write_json(path, document):
    staged = path.with_suffix(".tmp")
    staged.write_text(json.dumps(document, indent=2, allow_nan=False) + "\n")
    staged.replace(path)


def episode(env, model, seed):
    obs, _ = env.reset(seed=seed)
    visited = [env.last_frame["sceneName"]]
    reward_sum = 0.0
    for step in range(1, env.max_steps + 1):
        action, _ = model.predict(obs, deterministic=True)
        obs, reward, terminated, truncated, info = env.step(action)
        reward_sum += reward
        scene = env.last_frame["sceneName"]
        if scene and scene != visited[-1]:
            visited.append(scene)
        if terminated or truncated:
            return dict(steps=step, reward=reward_sum, reason=info["reason"], rooms=visited,
                        metrics=env.score.metrics())
    raise RuntimeError("Room evaluation exceeded the Gym step limit")


def train_branch(folder, source, env, columns, manifest, seed, steps, device):
    model = warm_start(source, env, columns, seed, device)
    env.deadline = time.monotonic() + 1800
    model.learn(total_timesteps=steps)
    env.close()
    folder.mkdir()
    model.save(folder / "model.zip")
    digest = sha(folder / "model.zip")
    metadata = {key: manifest[key] for key in ("schemaVersion", "botDomain", "featureNames", "historyLength", "actionSizes")}
    write_json(folder / "manifest.json", dict(**metadata, name=f"{env.domain}-{folder.name}-input-trial",
               supportsMaskedKnight=env.supports_masked, modelSHA256=digest))
    _, restored = export_policy(folder)
    write_parity_fixture(restored, folder / "parity.json")
    print(f"{folder.name} trained for {model.num_timesteps} steps", flush=True)
    return digest


def run_artifacts(args):
    state = json.loads((args.run / "state.json").read_text())
    domain = state["identity"]["domain"]
    if domain not in ("gameplay", "hacker"):
        raise ValueError("The PPO run has an unknown bot domain")
    models = args.support / "bot-v1" / "models" / domain
    champion = gym_checkpoint_path(models, state["champion"], args.run)
    manifest = json.loads((champion / "manifest.json").read_text())
    learner = state["learner"]
    if not isinstance(learner, str) or learner in ("", ".", "..") or Path(learner).name != learner:
        raise ValueError("The PPO run has an invalid learner filename")
    files = dict(learner=args.run / learner, champion=champion / "model.zip",
                 labels=args.run / "authored-ground.json", connections=args.run / "path-connections.json")
    return state, manifest, files


def require_run_hashes(state, manifest, observed):
    identity = state["identity"]
    expected = dict(learner=state["learnerSHA256"], champion=manifest["modelSHA256"],
                    labels=identity["labels"], connections=identity["pathConnections"])
    if (manifest["botDomain"] != identity["domain"] or manifest["featureNames"] != SCHEMAS.get(manifest["schemaVersion"])
            or any(observed.get(key) != digest for key, digest in expected.items())):
        raise ValueError("The selected learner, champion or authored path differs from its recorded identity")


def exit_objective(identity):
    objective = identity.get("objective")
    if objective is None:
        return None
    world = objective.get("world") if isinstance(objective, dict) else None
    if (not isinstance(world, list) or len(world) != 2 or objective.get("scene") != "Tutorial_01"
            or any(type(value) not in (int, float) or not -sys.float_info.max <= value <= sys.float_info.max
                   for value in world)):
        raise ValueError("The PPO run has an invalid Tutorial exit objective")
    return world


def portable_parity(args):
    report_path = args.output / "comparison.json"
    report_bytes = report_path.read_bytes()
    report = json.loads(report_bytes)
    report_digest = hashlib.sha256(report_bytes).hexdigest()
    domain, schema, columns = (report[key] for key in ("domain", "schema", "inputColumns"))
    if (domain not in ("gameplay", "hacker") or schema not in (14, 15, 16)
            or set(report["models"]) != {"full", "compact"}):
        raise ValueError("The comparison requires both trained branches and a supported observation schema")
    names = SCHEMAS[schema]
    if (not isinstance(columns, list) or not columns
            or any(type(column) is not int or not 0 <= column < len(names) * HISTORY_LENGTH for column in columns)
            or columns != sorted(set(columns))):
        raise ValueError("The comparison has an invalid compact input projection")

    source_files = {}
    if args.run is not None:
        state, manifest, source_files = run_artifacts(args)
        source_hashes = {key: sha(file) for key, file in source_files.items()}
        require_run_hashes(state, manifest, source_hashes)
        if ((domain, schema) != (state["identity"]["domain"], manifest["schemaVersion"])
                or any(report[key] != state[key] for key in ("learner", "champion", "round"))
                or report.get("exitPathObjective") != exit_objective(state["identity"])
                or any(report["sha256"].get(key) != digest for key, digest in source_hashes.items())):
            raise ValueError("The comparison belongs to a different PPO run")

    native_files = {"executable": args.vision}
    if USES_MANAGED_VISION_HOST:
        for name in ("HollowKnightVision.Windows.Host.dll", "HollowKnightVision.Windows.Core.dll"):
            assembly = args.vision.with_name(name)
            if assembly.is_file():
                native_files[name] = assembly
    native_hashes = {name: sha(file) for name, file in native_files.items()}
    verified_files = {report_path: report_digest, **{path: native_hashes[key] for key, path in native_files.items()}}
    if source_files:
        verified_files.update({path: source_hashes[key] for key, path in source_files.items()})
    branches = {}
    for role in ("full", "compact"):
        folder = args.output / role
        inputs = {name: folder / name for name in ("manifest.json", "model.zip", "runtime-policy.json",
                                                   "runtime-manifest.json", "parity.json")}
        fingerprints = {name: sha(path) for name, path in inputs.items()}
        digest = report["models"][role]
        if fingerprints["model.zip"] != digest:
            raise ValueError(f"The saved {role} branch differs from training")
        branch = json.loads(inputs["manifest.json"].read_bytes())
        policy = json.loads(inputs["runtime-policy.json"].read_bytes())
        if (branch.get("botDomain") != domain or branch.get("schemaVersion") != schema
                or branch.get("modelSHA256") != digest or policy.get("sourceCheckpointSHA256") != digest
                or policy.get("observationSchemaVersion") != schema
                or any(document.get("featureNames") != names or document.get("historyLength") != HISTORY_LENGTH
                       or document.get("actionSizes") != ACTION_SIZES for document in (branch, policy))
                or policy.get("inputColumns") != (columns if role == "compact" else None)):
            raise ValueError(f"The saved {role} branch has a different observation or action contract")
        actor = RuntimeActor(policy, len(names) * HISTORY_LENGTH)
        verify_actor_tensors(actor, load_policy_tensors(inputs["model.zip"], digest))
        verification = subprocess.run([args.vision, "--hacker-gym-observations", "verify", folder, inputs["parity.json"]],
                                      capture_output=True, text=True, timeout=45)
        if verification.returncode:
            raise ValueError(f"Native verification failed for {role}: {verification.stderr.strip() or verification.stdout.strip()}")
        branches[role] = fingerprints
        verified_files.update({path: fingerprints[name] for name, path in inputs.items()})
    if any(sha(path) != expected for path, expected in verified_files.items()):
        raise ValueError("A comparison artifact or Vision runtime changed during verification")
    return dict(schemaVersion=1, gameLaunched=False, domain=domain, observationSchema=schema, sourceRunVerified=bool(source_files),
                comparisonSHA256=report_digest, visionSHA256=native_hashes, branches=branches)


def compare(args):
    state, manifest, files = run_artifacts(args)
    identity = state["identity"]
    domain = identity["domain"]
    objective = exit_objective(identity)
    mesa_software = getattr(args, "mesa_software", False)
    knight_localizer = getattr(args, "knight_localizer", None)
    renderer = linux_gameplay_renderer(domain, mesa_software)
    champion = files["champion"].parent
    schema = manifest["schemaVersion"]
    parent, labels, connections = (files[key] for key in ("learner", "labels", "connections"))
    files.update(vision=args.vision, game=args.game)
    if not USES_MANAGED_VISION_HOST:
        files["receiver"] = (args.game.parents[1] / "Resources/Data/Managed/Mods"
                             / "HollowKnightVisionInputReceiver/HollowKnightVisionInputReceiver.dll")

    def snapshot():
        hashes = {key: sha(path) for key, path in files.items()}
        if USES_MANAGED_VISION_HOST:
            # The managed apphost loads the encoder from managed assemblies.
            runtime = argparse.Namespace(vision=args.vision, game=args.game, domain=domain, support=args.support,
                                         knight_localizer=knight_localizer)
            hashes.update({key: value.lower() for key, value in managed_gym_identity(runtime).items()})
        return hashes

    if (identity.get("gameLaunchMode") == "standalone") != args.standalone:
        raise ValueError("Use the same --standalone setting as the original Gym experiment.")
    if identity.get("linuxGameplayRenderer") != renderer:
        raise ValueError("Use the same Linux Gameplay renderer as the original Gym experiment.")
    initial = snapshot()
    original_visual = identity.get("visualDetectorAndHUD")
    if USES_MANAGED_VISION_HOST and domain == "gameplay" and original_visual and initial["visualDetectorAndHUD"] != original_visual.lower():
        raise ValueError("Use the original Gameplay detector, localizers and HUD calibration.")
    require_run_hashes(state, manifest, initial)
    columns = policy_columns(schema, "motor")
    report_path = args.output / "comparison.json"
    env = HackerGym(game=args.game, vision=args.vision, labels=labels, path_connections=connections,
                    domain=domain, version=schema, supports_masked=manifest.get("supportsMaskedKnight", False),
                    max_steps=identity["max_steps"], stall_steps=identity["stall_steps"],
                    exit_path_objective=objective,
                    visual_support_root=args.support if USES_MANAGED_VISION_HOST else None, standalone=args.standalone,
                    knight_confirmation=knight_localizer, mesa_software=mesa_software)
    def verify_files():
        if snapshot() != initial:
            raise RuntimeError("A checkpoint, game input or executable changed during the comparison")
        if linux_gameplay_renderer(domain, mesa_software) != renderer:
            raise RuntimeError("The Linux Gameplay renderer changed during the comparison")
    try:
        if args.stage in ("all", "train"):
            source = PPO.load(parent, device="cpu")
            if args.steps <= 0 or args.steps % source.n_steps:
                raise ValueError(f"Choose a positive multiple of the PPO rollout length ({source.n_steps})")
            selected = training_device(args.device, source.policy, batch_size=source.batch_size, rollout=True,
                                       n_epochs=source.n_epochs)
            args.output.mkdir(parents=True, exist_ok=False)
            report = dict(domain=domain, round=state["round"], learner=state["learner"], champion=champion.name,
                          sha256=initial, schema=schema, inputColumns=columns, trainingSeed=args.seed,
                          stepsPerBranch=args.steps, trainingDevice=selected, evaluationSeeds=args.eval_seeds, models={}, trials=[])
            if objective is not None:
                report["exitPathObjective"] = objective
            write_json(report_path, report)
            for role, view in (("full", None), ("compact", columns)):
                verify_files()
                digest = train_branch(args.output / role, source, env, view, manifest, args.seed, args.steps, selected["effective"])
                verify_files()
                report["models"][role] = digest
                write_json(report_path, report)
            if args.stage == "train":
                return
        report = json.loads(report_path.read_text())
        if (set(report["models"]) != {"full", "compact"} or report["inputColumns"] != columns
                or any(report["sha256"][k] != initial[k] for k in ("learner", "champion", "labels", "connections"))):
            raise ValueError("The comparison requires both trained branches from the recorded run")
        if args.stage != "verify" and report.get("exitPathObjective") != objective:
            raise ValueError("The branches were trained with a different exit objective. Train both branches for this objective.")
        actors = {"champion": PPO.load(files["champion"], device="cpu")}
        for role, digest in report["models"].items():
            verify_files()
            folder = args.output / role
            if sha(folder / "model.zip") != digest:
                raise ValueError(f"The saved {role} branch differs from training")
            actors[role] = PPO.load(folder / "model.zip", device="cpu")
            if args.stage in ("all", "verify"):
                subprocess.run([args.vision, "--hacker-gym-observations", "verify", folder, folder / "parity.json"],
                               check=True, timeout=45)
        if args.stage in ("all", "verify"):
            verify_files()
            report["nativeParityVisionSHA256"] = initial.get("visionSource", initial["vision"])
            write_json(report_path, report)
            if args.stage == "verify":
                return
        if report["trials"] and report["evaluationSHA256"] != initial:
            archive = args.output / f"comparison-{time.time_ns()}.json"
            write_json(archive, report)
            print(f"Archived the previous build's trials in {archive.name}. Replaying all starts.", flush=True)
            report["trials"] = []
        report["evaluationSHA256"] = initial
        write_json(report_path, report)
        for index, seed in enumerate(report["evaluationSeeds"]):
            roles = list(actors)
            for role in roles[index % len(roles):] + roles[:index % len(roles)]:
                if any(row["role"] == role and row["seed"] == seed for row in report["trials"]):
                    continue
                verify_files()
                env.deadline = time.monotonic() + 600
                row = episode(env, actors[role], seed)
                env.close()
                verify_files()
                report["trials"].append(dict(role=role, seed=seed, **row))
                write_json(report_path, report)
                print(seed, role, row["reason"], row["metrics"]["pathProgress"], flush=True)
    finally:
        env.close()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run", type=Path, help="Existing PPO run with a verified learner; optional for offline verification")
    parser.add_argument("--support", type=Path, help="Gym trainer support directory for a custom run location")
    parser.add_argument("--game", type=Path, help="Modded Hollow Knight executable; omit with --stage verify for an offline report")
    parser.add_argument("--standalone", action="store_true", help="Launch a standalone game installation without Steam launch variables")
    add_gameplay_arguments(parser)
    parser.add_argument("--vision", type=Path, default=VISION)
    parser.add_argument("--output", type=Path, required=True, help="Experiment directory")
    parser.add_argument("--stage", choices=("all", "train", "evaluate", "verify"), default="all",
                        help="Train weights, evaluate paired starts, verify the native export, or run all stages")
    parser.add_argument("--steps", type=int, default=512)
    parser.add_argument("--seed", type=int, default=100071)
    parser.add_argument("--eval-seeds", nargs="+", type=int, default=[23112301, 23112302, 23112303])
    add_device_argument(parser)
    args = parser.parse_args(argv)
    offline = args.stage == "verify" and args.game is None
    if not offline and (args.run is None or args.game is None):
        parser.error("Specify --run and --game for live comparison stages")
    if not offline and (len(set(args.eval_seeds)) != len(args.eval_seeds) or args.seed in args.eval_seeds):
        parser.error("Training and evaluation require distinct seeds")
    args.vision = args.vision.resolve()
    if args.run is not None:
        args.run = args.run.resolve()
    if args.game is not None:
        args.game = args.game.resolve()
    if args.support is None and args.run is not None:
        # Preserve relocated libraries. Runs written with the trainer's --output
        # still share its normal model library and worker lock.
        library = args.run.parent.parent.parent
        args.support = library if args.run.parent == library / "bot-v1/gym" else SUPPORT
    args.support = (args.support or SUPPORT).resolve()
    torch.set_num_threads(1)
    if offline:
        try:
            print(json.dumps(portable_parity(args), indent=2))
        except (OSError, ValueError, KeyError, TypeError, RuntimeError, BadZipFile, UnpicklingError,
                subprocess.TimeoutExpired) as error:
            parser.exit(1, f"{parser.prog}: {error}\n")
        return
    with exclusive_file_lock(args.support / "bot-v1/gym/worker.lock", wait=False):
        compare(args)


if __name__ == "__main__":
    main()
