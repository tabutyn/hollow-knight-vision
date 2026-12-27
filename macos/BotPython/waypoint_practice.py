"""Practice short King's Pass crossings or evaluate saved Atlas pins with real Gym physics."""
import argparse
from contextlib import ExitStack
from dataclasses import dataclass
import hashlib
import itertools
import json
import os
from pathlib import Path
from pickle import UnpicklingError
import shutil
import signal
import subprocess
import tempfile
from types import SimpleNamespace
import uuid
from zipfile import BadZipFile

import gymnasium as gym

from bot_training_device import add_device_argument, training_device
from bot_training_ipc import exclusive_file_lock
from export_bot_policy import load_policy_tensors
from hacker_gym import HackerGym, save_json, validate_standalone_game
from hkv_bot_dataset import CAMERA_VELOCITY_POLICY_VERSION, HISTORY_LENGTH, SCHEMAS, TRAVERSE_ACTION_SIZES

VERSION = CAMERA_VELOCITY_POLICY_VERSION
BUNDLED_ACTOR_SHA256 = "4538f75904eea585ebbc173938536eb2f6e61054adca88d18e3d32734bcdf2ea"
# The y values identify an authored support. Targets use the exact ordinate in the loaded map.
COURSES = (
    ("middle", ((81.4, 26), (89.4, 26)), ((78.9, 29.86), (77.8, 29.86))),
    ("lower", ((137.6, 6.07), (139.4, 6.07)), ((133.4, 10.03), (129.4, 10.03))),
)


@dataclass(frozen=True)
class Crossing:
    name: str
    start: dict
    target: dict


def authored_king_pass_floors(labels):
    return [line for line in json.loads(Path(labels).read_text())["lines"]
            if line.get("sceneName") == "Tutorial_01" and line.get("kind") == "positive"
            and not line.get("seededFromDetector")]


def course_points(labels, stage):
    lines = authored_king_pass_floors(labels)
    def point(x, y, number):
        floors = [line for line in lines if line["minimumWorldX"] <= x <= line["maximumWorldX"]
                  and abs(line["worldY"] - y) <= .2]
        if len(floors) != 1:
            raise ValueError(f"Expected one authored floor at {x}, {y}")
        floor = floors[0]
        return dict(id=str(uuid.uuid5(uuid.NAMESPACE_URL, f"hkv:{floor['id']}:{x}")), scene="Tutorial_01",
                    number=number, world=[x, floor["worldY"]])
    crossings = []
    for i, (name, a, b) in enumerate(COURSES):
        for j, (src, dst) in enumerate(((a, b), (b, a))):
            crossings.append(Crossing(f"{name}-{j + 1}", point(*src[stage], 2*i+j+1), point(*dst[0], 2*i+2-j)))
    return crossings


def fresh(env, source, target, seed):
    x, y = source["world"]
    _, info = env.reset(seed=seed, options=dict(ground_start=dict(x=x, floorY=y), waypoint=source))
    if not env.at_waypoint:
        raise RuntimeError(f"Seed {seed} settled outside its source waypoint: {info['groundStart']}")
    obs = env.retarget(target)
    if not env.path_reachable or not env.usable:
        raise RuntimeError(f"No measured route from {source['world']} to {target['world']}: {env.issues}")
    return obs, info


class Practice(gym.Wrapper):
    def __init__(self, env, crossings, first_seed, log):
        super().__init__(env)
        self.crossings = crossings
        self.first_seed = first_seed
        self.episodes = 0
        self.log = log

    def reset(self, *, seed=None, options=None):
        case = self.crossings[self.episodes % len(self.crossings)]
        episode_seed = self.first_seed + self.episodes
        if not 100000 <= episode_seed < 500000:
            raise ValueError("Practice seeds exhausted")
        self.episodes += 1
        obs, info = fresh(self.env, case.start, case.target, episode_seed)
        self.current = dict(crossing=case.name, seed=episode_seed, groundStart=info["groundStart"])
        self.decisions = 0
        self.record(dict(event="start", **self.current))
        return obs, info

    def record(self, event):
        with self.log.open("a") as f:
            f.write(json.dumps(event, allow_nan=False) + "\n")

    def step(self, action):
        obs, reward, done, truncated, info = self.env.step(action)
        self.decisions += 1
        if self.decisions >= 160 and not done and not truncated:
            truncated = True
            info["reason"] = "time-limit"
        if done or truncated:
            self.record(dict(event="end", seed=self.current["seed"], decisions=self.decisions,
                             reason=info["reason"], contact=info["waypointContact"], damage=info["damage"]))
        return obs, reward, done, truncated, info


def leg(env, limit):
    f = env.last_frame
    start = dict(tick=f["ticks"], health=f["health"], episode=f["episode"])
    for decision in range(1, limit+1):
        action = env.evaluation_action if env.usable else env.neutral
        _, _, done, truncated, info = env.step(action)
        if done or truncated:
            break
    f = env.last_frame
    return dict(reason=info["reason"] or "time-limit", contact=info["waypointContact"], decisions=decision,
                start=start, end=dict(tick=f["ticks"], health=f["health"], episode=f["episode"]))


def export_candidate(model, dest, parent, steps, device, inputs):
    from export_bot_policy import export_policy
    # Publish all three verified files together, only after the optimizer and export succeed.
    with tempfile.TemporaryDirectory(dir=dest.parent) as temp:
        stage = Path(temp) / "candidate"
        stage.mkdir()
        model.save(stage / "model.zip")
        digest = hashlib.sha256((stage / "model.zip").read_bytes()).hexdigest()
        save_json(stage / "manifest.json", dict(name=dest.name, schemaVersion=VERSION, actionSizes=TRAVERSE_ACTION_SIZES,
                  featureNames=SCHEMAS[VERSION], historyLength=HISTORY_LENGTH, modelSHA256=digest,
                  traverseInputFrame="frontierRelative", parentSHA256=parent, trainingSteps=steps, device=device,
                  trainingInputs=inputs))
        export_policy(stage)
        stage.rename(dest)


def sha256(path):
    with path.open("rb") as stream:
        digest = hashlib.sha256()
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
        return digest.hexdigest()


def snapshot_actor(actor, source):
    if actor == "bundled":
        return actor, {}
    directory = Path(actor).resolve()
    snapshot = source / "actor"
    snapshot.mkdir()
    for name in ("runtime-manifest.json", "runtime-policy.json", "model.zip"):
        shutil.copyfile(directory / name, snapshot / name)
    for name in ("pit-model.zip", "atlas-model.zip"):
        if (directory / name).is_file():
            shutil.copyfile(directory / name, snapshot / name)
    return str(snapshot), {path.name: sha256(path) for path in sorted(snapshot.iterdir())}


def benchmark_runtime_reader(args):
    from train_hacker_gym import SUPPORT, USES_MANAGED_VISION_HOST, gym_identity_reader

    identity = gym_identity_reader(SimpleNamespace(domain="hacker", game=args.game, vision=args.vision,
                                                   support=args.support or SUPPORT))
    managed = (args.game.parent / "hollow_knight_Data/Managed" if USES_MANAGED_VISION_HOST
               else args.game.parents[1] / "Resources/Data/Managed")
    scripts = [Path(__file__).with_name(name) for name in
               ("waypoint_practice.py", "hacker_gym.py", "bot_training_ipc.py", "hkv_bot_dataset.py")]

    def read():
        assemblies = [managed / "Assembly-CSharp.dll", managed / "MMHOOK_Assembly-CSharp.dll"]
        assemblies.extend(sorted((managed / "Mods").rglob("*.dll")))
        return dict(**identity(), standalone=args.standalone, gameExecutableSHA256=sha256(args.game),
                    gameAssemblies={path.relative_to(managed).as_posix(): sha256(path) for path in assemblies},
                    trainer={path.name: sha256(path) for path in scripts})
    return read


def benchmark_identity(args, sequences, first_seed, limit, actor_hash, actor_files, inputs):
    schedule = [dict(seed=seed, order=[point["id"] for point in sequence])
                for seed, sequence in enumerate(sequences, first_seed)]
    return dict(schemaVersion=1, actorSHA256=actor_hash, actorFiles=actor_files, inputs=inputs,
                plan=dict(mode=args.mode, stage=args.stage, decisionLimit=limit, schedule=schedule))


def read_benchmark(output, expected, runtime=None):
    report = json.loads(output.read_text())
    if not isinstance(report, dict) or type(report.get("schemaVersion")) is not int or report["schemaVersion"] != 1:
        raise ValueError("Choose a waypoint report with resume metadata")
    for key, reason in (("plan", "benchmark mode, stage, or trial schedule"),
                        ("actorSHA256", "Traverse checkpoint"), ("actorFiles", "native actor export"),
                        ("inputs", "authored ground, path connections, or waypoint pins")):
        if report.get(key) != expected[key]:
            raise ValueError(f"The resume report has a different {reason}")
    if not isinstance(report.get("runtime"), dict):
        raise ValueError("The resume report is missing its game and trainer runtime")
    if runtime is not None and report["runtime"] != runtime:
        raise ValueError("The resume report has a different game or trainer runtime")
    schedule = expected["plan"]["schedule"]
    trials = report.get("trials")
    if not isinstance(trials, list) or len(trials) > len(schedule):
        raise ValueError("The resume report has an invalid list of completed trials")
    for trial, planned in zip(trials, schedule):
        if (not isinstance(trial, dict) or type(trial.get("seed")) is not int or trial["seed"] != planned["seed"]
                or trial.get("order") != planned["order"] or not isinstance(trial.get("groundStart"), dict)):
            raise ValueError(f"The resume report does not match planned seed {planned['seed']}")
        legs = trial.get("legs")
        order = planned["order"]
        if not isinstance(legs, list) or not 1 <= len(legs) < len(order):
            raise ValueError(f"The resume report has invalid legs for seed {planned['seed']}")
        for index, leg_result in enumerate(legs):
            if (not isinstance(leg_result, dict) or leg_result.get("source") != order[index]
                    or leg_result.get("target") != order[index + 1] or not isinstance(leg_result.get("reason"), str)
                    or not leg_result["reason"] or (index < len(legs) - 1 and leg_result["reason"] != "waypoint-arrived")):
                raise ValueError(f"The resume report has invalid legs for seed {planned['seed']}")
        arrived = legs[-1]["reason"] == "waypoint-arrived"
        complete = len(legs) == len(order) - 1 and arrived
        if trial.get("complete") is not complete or (arrived and not complete):
            raise ValueError(f"The resume report has an invalid outcome for seed {planned['seed']}")
    return report


def save_benchmark(output, report):
    # Each writer gets its own temporary path, even for reports with the same stem.
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(mode="w", dir=output.parent, prefix=".waypoint-", delete=False) as stream:
            temporary = Path(stream.name)
            json.dump(report, stream, allow_nan=False)
            stream.write("\n")
        temporary.replace(output)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def evaluate(env, sequences, output, report, check_runtime):
    trials = report["trials"]
    plan = report["plan"]
    remaining = len(trials)
    for sequence, planned in zip(sequences[remaining:], plan["schedule"][remaining:], strict=True):
        check_runtime()
        seed = planned["seed"]
        start = sequence[0]
        _, info = fresh(env, start, sequence[1], seed)
        results = []
        for i, target in enumerate(sequence[1:]):
            if i:
                env.retarget(target)
            result = leg(env, plan["decisionLimit"])
            result.update(source=sequence[i]["id"], target=target["id"])
            results.append(result)
            if result["reason"] != "waypoint-arrived":
                break
        passed = len(results) == len(sequence)-1 and all(r["reason"] == "waypoint-arrived" for r in results)
        check_runtime()
        trials.append(dict(**planned, groundStart=info["groundStart"], complete=passed, legs=results))
        save_benchmark(output, report)
        print(seed, [p["number"] for p in sequence], [r["reason"] for r in results], flush=True)


def pin_sequences(mode, pins_path, labels, order=None):
    numbers = list(order or (1, 2, 3, 4))
    message = "Supply distinct saved King's Pass pins numbered 1–4" if order is None else "Choose at least two distinct saved King's Pass waypoint numbers"
    if len(numbers) < 2 or len(set(numbers)) != len(numbers) or any(number <= 0 for number in numbers) or pins_path is None:
        raise ValueError(message)
    pins = json.loads(pins_path.read_text())
    if not isinstance(pins, list) or any(not isinstance(p, dict) for p in pins):
        raise ValueError("Invalid saved waypoint document")
    wanted = set(numbers)
    points = [point for point in pins if point.get("scene") == "Tutorial_01"
              and type(point.get("number")) is int and point["number"] in wanted]
    if len(points) != len(wanted) or {point["number"] for point in points} != wanted:
        raise ValueError(message)

    floors = authored_king_pass_floors(labels)
    identifiers = set()
    for point in points:
        try:
            identifier = uuid.UUID(point.get("id", ""))
        except (TypeError, ValueError, AttributeError) as error:
            raise ValueError("Invalid saved waypoint identity") from error
        world = point.get("world")
        if (not identifier.int or identifier in identifiers or not isinstance(world, list)
                or len(world) != 2 or not all(type(value) in (int, float) and -1_000_000 <= value <= 1_000_000 for value in world)):
            raise ValueError("Invalid saved waypoint coordinates or duplicate identity")
        identifiers.add(identifier)
        x, y = world
        if not any(floor["minimumWorldX"] <= x <= floor["maximumWorldX"] and abs(floor["worldY"] - y) <= .02 for floor in floors):
            raise ValueError(f"Waypoint {point['number']} is outside the authored King's Pass floors")
    by_number = {point["number"]: point for point in points}
    ordered = [by_number[number] for number in numbers]
    if order is not None:
        return [ordered]
    if mode == "orders":
        return list(itertools.permutations(ordered))
    return [pair for pair in itertools.permutations(ordered, 2) for _ in range(10)]


def verify_actor(args, actor):
    if actor != "bundled":
        directory = Path(actor).resolve()
        actor = str(directory)
        runtime = json.loads((directory / "runtime-manifest.json").read_text())
        actor_hash = runtime["sourceCheckpointSHA256"]
        policy = json.loads((directory / "runtime-policy.json").read_text())
        if policy.get("observationSchemaVersion") != VERSION or policy.get("traverseInputFrame") != "frontierRelative":
            raise ValueError("Choose a schema-17 frontier-relative Traverse export")
    else:
        actor_hash = BUNDLED_ACTOR_SHA256
    verify_native_route(args, actor)
    return actor_hash


def verify_native_route(args, actor=None):
    encoder = {key: value for key, value in os.environ.items() if not key.startswith("HKV_GYM_")}
    encoder.update(HKV_GYM_TRAVERSE_FRAME="1", HKV_GYM_INPUT_FRAME="frontierRelative",
                   HKV_ATLAS_PATH_CONNECTIONS=str(args.connections))
    if actor is not None:
        encoder.update(HKV_GYM_EVALUATION_ACTOR=actor, HKV_GYM_EVALUATION_SEED="0")
    checked = subprocess.run([args.vision, "--hacker-gym-observations", str(VERSION), args.labels],
                             input="", env=encoder, text=True, capture_output=True, timeout=20)
    if checked.returncode:
        raise ValueError(checked.stderr.strip() or "The native host could not verify the Traverse route inputs")


def verify_archived_crossing_parent(args, digest, manifest):
    names = SCHEMAS[VERSION]
    if manifest is not None and (manifest.get("schemaVersion") != VERSION or manifest.get("featureNames") != names
                                 or manifest.get("historyLength") != HISTORY_LENGTH
                                 or manifest.get("actionSizes") != TRAVERSE_ACTION_SIZES):
        raise ValueError("The parent checkpoint has incompatible Traverse observations or controls")
    weights = load_policy_tensors(args.parent, digest)
    head = weights.get("action_net.weight")
    actor_input = weights.get("mlp_extractor.policy_net.0.weight", head)
    critic_input = weights.get("mlp_extractor.value_net.0.weight", weights.get("value_net.weight"))
    expected_width = len(names) * HISTORY_LENGTH
    if (head is None or head.ndim != 2 or head.shape[0] != sum(TRAVERSE_ACTION_SIZES)
            or actor_input.ndim != 2 or critic_input is None or critic_input.ndim != 2
            or actor_input.shape[1] != critic_input.shape[1]):
        raise ValueError("The parent checkpoint has incompatible Traverse tensors")
    if actor_input.shape[1] == expected_width:
        verify_native_route(args)
    else:
        directory = args.parent.parent
        if args.parent.name != "model.zip" or not (directory / "runtime-policy.json").is_file():
            raise ValueError("Provide the native export alongside a compact Traverse parent checkpoint")
        policy = json.loads((directory / "runtime-policy.json").read_text())
        columns = policy.get("inputColumns")
        if (not isinstance(columns, list) or len(columns) != actor_input.shape[1]
                or verify_actor(args, str(directory)) != digest):
            raise ValueError("The compact Traverse export differs from its parent weights")


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("mode", choices=("train", "local-gate", "pairs", "orders"))
    for name in ("vision", "labels", "connections"):
        ap.add_argument("--"+name, required=True, type=Path)
    ap.add_argument("--game", type=Path)
    ap.add_argument("--output", type=Path)
    ap.add_argument("--resume", action="store_true", help="Continue a pairs, orders, or local-gate report at --output")
    ap.add_argument("--standalone", action="store_true", help="Launch a standalone game installation without Steam launch variables")
    ap.add_argument("--support", type=Path, help="Share the Gym worker lock with this Vision library")
    checks = ap.add_mutually_exclusive_group()
    checks.add_argument("--check-ready", action="store_true", help="Verify the planned experiment without starting the game")
    checks.add_argument("--check-library", action="store_true", help="Verify the plan without an installed game or creating run output")
    ap.add_argument("--pins", type=Path)
    ap.add_argument("--order", type=int, nargs="+", help="Test one explicit pin order with orders mode")
    ap.add_argument("--parent", type=Path, help="Schema-17 frontierRelative PPO checkpoint for training")
    ap.add_argument("--actor", default="bundled", help="Native model directory or verified bundled batch 202")
    ap.add_argument("--stage", type=int, choices=(0, 1), default=0)
    ap.add_argument("--previous-gate", type=Path)
    ap.add_argument("--steps", type=int, default=512)
    ap.add_argument("--seed", type=int, default=210000, help="First training seed")
    add_device_argument(ap)
    args = ap.parse_args()
    if not args.check_library and (args.game is None or args.output is None):
        ap.error("--game and --output are required for training, evaluation, and game readiness checks")
    if args.resume and (args.mode == "train" or args.output is None):
        ap.error("--resume requires --output and a benchmark mode (pairs, orders, or local-gate)")
    def stop(_signal, _frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, stop)
    if args.game is not None:
        args.game = args.game.resolve()
    args.vision = args.vision.resolve()
    if args.output is not None:
        args.output = args.output.resolve()
    if args.order is not None and args.mode != "orders":
        ap.error("Use --order with orders mode")
    if args.resume and not args.output.is_file():
        ap.error("Choose an existing waypoint benchmark report to resume")
    if not args.resume and not args.check_library and (args.output.exists() or (
            args.mode == "train" and args.output.with_suffix(".episodes.jsonl").exists())):
        ap.error("Choose a new output path for this experiment")
    try:
        with ExitStack() as stack:
            source = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="hkv-waypoint-inputs-")))
            hashes = {}
            for name in ("labels", "connections", "pins"):
                path = getattr(args, name)
                if path is None:
                    continue
                snapshot = source / (name + ".json")
                shutil.copyfile(path, snapshot)
                hashes[name + "SHA256"] = sha256(snapshot)
                setattr(args, name, snapshot)
            return run(args, hashes, source, stack)
    except KeyboardInterrupt:
        ap.exit(130, "Waypoint practice stopped. Completed trials are saved.\n")
    except BlockingIOError:
        ap.exit(1, "A Gym worker is already running for this library.\n")
    except (ValueError, OSError, RuntimeError, KeyError, TypeError, subprocess.TimeoutExpired, BadZipFile, UnpicklingError) as error:
        ap.exit(1, f"{error}\n")


def run(args, hashes, snapshot, stack):
    training = args.mode == "train"
    limit = 180 if args.mode in ("train", "local-gate") else 1000
    if not args.check_library:
        if not args.game.is_file():
            raise ValueError("Choose the installed modded Hollow Knight executable")
        if args.standalone:
            validate_standalone_game(args.game)
    if not isinstance(json.loads(args.connections.read_text()), dict):
        raise ValueError("Invalid Atlas path connections")
    if training:
        if not args.parent or args.steps < 64 or args.steps % 64:
            raise ValueError("Training requires --parent and a positive multiple of 64 decisions")
        if not 100000 <= args.seed < 500000:
            raise ValueError("Use training seeds between 100000 and 499999")
        actor_hash = sha256(args.parent)
        # Batch 202 used the frontier-relative motor. Reject ambiguous parent weights.
        manifest = None
        if actor_hash != BUNDLED_ACTOR_SHA256:
            manifest = json.loads(args.parent.with_name("manifest.json").read_text())
            if manifest.get("modelSHA256") != actor_hash or manifest.get("traverseInputFrame") != "frontierRelative":
                raise ValueError("Unknown parent motor coordinate frame")
    else:
        args.actor, actor_files = snapshot_actor(args.actor, snapshot)
        actor_hash = verify_actor(args, args.actor)
    if args.mode in ("train", "local-gate"):
        cases = course_points(args.labels, args.stage)
        if args.stage == 1:
            previous = course_points(args.labels, 0)
            gate = json.loads(args.previous_gate.read_text()) if args.previous_gate else {}
            if gate.get("actorSHA256") != actor_hash:
                raise ValueError("Supply the preceding local gate for these weights")
            if gate.get("inputs") is not None and gate["inputs"] != hashes:
                raise ValueError("Supply a preceding local gate with the same authored ground and path connections")
            for i, case in enumerate(previous):
                seeds = {500000 + i*10 + j for j in range(10)}
                wins = {r["seed"] for r in gate["trials"] if r["seed"] in seeds and r["complete"]
                        and r["order"] == [case.start["id"], case.target["id"]]}
                if len(wins) < 8:
                    raise ValueError("The preceding local gate requires eight of ten in each direction")
        sequences = [[case.start, case.target] for case in cases for _ in range(10)]
        first_seed = 500000 + 100 * args.stage
    else:
        sequences = pin_sequences(args.mode, args.pins, args.labels, args.order)
        first_seed = 610000 if args.mode == "orders" else 600000
    if not training:
        benchmark = benchmark_identity(args, sequences, first_seed, limit, actor_hash, actor_files, hashes)
    if training and args.check_library:
        verify_archived_crossing_parent(args, actor_hash, manifest)
    elif training:
        import torch
        from stable_baselines3 import PPO
        torch.set_num_threads(1)
        source = PPO.load(args.parent, device="cpu")
        if (source.observation_space.shape != (len(SCHEMAS[VERSION]) * HISTORY_LENGTH,)
                or tuple(getattr(source.action_space, "nvec", ())) != tuple(TRAVERSE_ACTION_SIZES)):
            raise ValueError("The parent checkpoint has incompatible Traverse observations or controls")
    if args.check_ready or args.check_library:
        report = dict(mode=args.mode, stage=args.stage, actorSHA256=actor_hash, inputs=hashes, gameLaunched=False)
        if training:
            report.update(trainingDecisions=args.steps, crossings=[case.name for case in cases])
        else:
            report.update(trials=len(sequences), legs=sum(len(sequence) - 1 for sequence in sequences))
            if args.resume:
                runtime = benchmark_runtime_reader(args)() if args.check_ready else None
                completed = len(read_benchmark(args.output, benchmark, runtime)["trials"])
                report.update(completedTrials=completed, remainingTrials=len(sequences) - completed)
        print(json.dumps(report, indent=2))
        return 0

    if args.support is not None:
        shared = args.support / "bot-v1" / "gym"
        shared.mkdir(parents=True, exist_ok=True)
        stack.enter_context(exclusive_file_lock(shared / "worker.lock", wait=False))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    if not training:
        try:
            stack.enter_context(exclusive_file_lock(args.output.with_name(f".{args.output.name}.lock"), wait=False))
        except BlockingIOError as error:
            raise ValueError("This waypoint report is already in use") from error
        if not args.resume and args.output.exists():
            raise ValueError("Choose a new output path for this experiment")
        read_runtime = benchmark_runtime_reader(args)
        runtime = read_runtime()
        if args.resume:
            benchmark = read_benchmark(args.output, benchmark, runtime)
            completed = len(benchmark["trials"])
            print(f"{completed} of {len(sequences)} trials already recorded.", flush=True)
            if completed == len(sequences):
                return 0
        else:
            benchmark.update(runtime=runtime, trials=[])
            save_benchmark(args.output, benchmark)

        def check_runtime():
            if read_runtime() != runtime:
                raise ValueError("The game or trainer runtime changed during this benchmark")

    env = HackerGym(game=args.game, vision=args.vision, labels=args.labels, path_connections=args.connections,
                    version=VERSION, traverse_frame=True, traverse_controls=True, motor_frame="frontierRelative",
                    evaluation_actor=None if training else args.actor, max_steps=100000, stall_steps=180,
                    standalone=args.standalone)
    try:
        if training:
            parent = actor_hash
            device = training_device(args.device, source.policy, rollout=True, batch_size=32, n_envs=1, n_epochs=3)
            practice = Practice(env, cases, args.seed, args.output.with_suffix(".episodes.jsonl"))
            model = PPO.load(args.parent, env=practice, device=device["effective"], seed=args.seed, n_steps=64,
                             batch_size=32, n_epochs=3, learning_rate=.000035, ent_coef=.01, target_kl=.015)
            model.learn(total_timesteps=args.steps)
            export_candidate(model, args.output, parent, args.steps, device, hashes)
            print(args.output, flush=True)
        else:
            evaluate(env, sequences, args.output, benchmark, check_runtime)
    finally:
        env.close()
    return 0


if __name__ == "__main__":
    main()
