"""Practice short King's Pass crossings or evaluate saved Atlas pins with real Gym physics."""
import argparse
from dataclasses import dataclass
import hashlib
import itertools
import json
from pathlib import Path
import tempfile
import uuid

import gymnasium as gym

from bot_training_device import add_device_argument, training_device
from hacker_gym import HackerGym, save_json
from hkv_bot_dataset import CAMERA_VELOCITY_POLICY_VERSION, HISTORY_LENGTH, SCHEMAS, TRAVERSE_ACTION_SIZES

VERSION = CAMERA_VELOCITY_POLICY_VERSION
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


def course_points(labels, stage):
    lines = json.loads(Path(labels).read_text())["lines"]
    def point(x, y, number):
        floors = [line for line in lines if line["kind"] == "positive" and line["sceneName"] == "Tutorial_01"
                  and line["minimumWorldX"] <= x <= line["maximumWorldX"] and abs(line["worldY"] - y) <= .2]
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


def export_candidate(model, dest, parent, steps, device):
    from export_bot_policy import export_policy
    # Publish all three verified files together, only after the optimizer and export succeed.
    with tempfile.TemporaryDirectory(dir=dest.parent) as temp:
        stage = Path(temp) / "candidate"
        stage.mkdir()
        model.save(stage / "model.zip")
        digest = hashlib.sha256((stage / "model.zip").read_bytes()).hexdigest()
        save_json(stage / "manifest.json", dict(name=dest.name, schemaVersion=VERSION, actionSizes=TRAVERSE_ACTION_SIZES,
                  featureNames=SCHEMAS[VERSION], historyLength=HISTORY_LENGTH, modelSHA256=digest,
                  traverseInputFrame="frontierRelative", parentSHA256=parent, trainingSteps=steps, device=device))
        export_policy(stage)
        stage.rename(dest)


def evaluate(env, sequences, seeds, output, limit, actor_hash):
    reports = []
    for sequence, seed in zip(sequences, seeds, strict=True):
        start = sequence[0]
        _, info = fresh(env, start, sequence[1], seed)
        results = []
        for i, target in enumerate(sequence[1:]):
            if i:
                env.retarget(target)
            result = leg(env, limit)
            result.update(source=sequence[i]["id"], target=target["id"])
            results.append(result)
            if result["reason"] != "waypoint-arrived":
                break
        passed = len(results) == len(sequence)-1 and all(r["reason"] == "waypoint-arrived" for r in results)
        reports.append(dict(seed=seed, order=[p["id"] for p in sequence], groundStart=info["groundStart"],
                            complete=passed, legs=results))
        save_json(output, dict(actorSHA256=actor_hash, trials=reports))
        print(seed, [p["number"] for p in sequence], [r["reason"] for r in results], flush=True)
    return reports


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("mode", choices=("train", "local-gate", "pairs", "orders"))
    for name in ("game", "vision", "labels", "connections", "output"):
        ap.add_argument("--"+name, required=True, type=Path)
    ap.add_argument("--pins", type=Path)
    ap.add_argument("--parent", type=Path, help="Schema-17 frontierRelative PPO checkpoint for training")
    ap.add_argument("--actor", default="bundled", help="Native model directory or verified bundled batch 202")
    ap.add_argument("--stage", type=int, choices=(0, 1), default=0)
    ap.add_argument("--previous-gate", type=Path)
    ap.add_argument("--steps", type=int, default=512)
    ap.add_argument("--seed", type=int, default=210000, help="First training seed")
    add_device_argument(ap)
    args = ap.parse_args()
    if args.output.exists() or (args.mode == "train" and args.output.with_suffix(".episodes.jsonl").exists()):
        ap.error("Choose a new output path for this experiment")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    training = args.mode == "train"
    limit = 180 if args.mode in ("train", "local-gate") else 1000
    env = HackerGym(game=args.game, vision=args.vision, labels=args.labels, path_connections=args.connections,
                    version=VERSION, traverse_frame=True, traverse_controls=True, motor_frame="frontierRelative",
                    evaluation_actor=None if training else args.actor, max_steps=100000, stall_steps=180)
    try:
        if training:
            if not args.parent:
                ap.error("Specify the parent checkpoint")
            actor_hash = hashlib.sha256(args.parent.read_bytes()).hexdigest()
        else:
            actor_hash = ("4538f75904eea585ebbc173938536eb2f6e61054adca88d18e3d32734bcdf2ea"
                          if args.actor == "bundled" else json.loads((Path(args.actor) / "runtime-manifest.json").read_text())["sourceCheckpointSHA256"])
        if args.mode in ("train", "local-gate"):
            cases = course_points(args.labels, args.stage)
            if args.stage == 1:
                previous = course_points(args.labels, 0)
                gate = json.loads(args.previous_gate.read_text()) if args.previous_gate else {}
                if gate.get("actorSHA256") != actor_hash:
                    ap.error("Supply the preceding local gate for these weights")
                for i, case in enumerate(previous):
                    seeds = {500000 + i*10 + j for j in range(10)}
                    wins = {r["seed"] for r in gate["trials"] if r["seed"] in seeds and r["complete"]
                            and r["order"] == [case.start["id"], case.target["id"]]}
                    if len(wins) < 8:
                        ap.error("The preceding local gate requires eight of ten in each direction")
        if training:
            import torch
            from stable_baselines3 import PPO
            if not args.parent or args.steps < 64 or args.steps % 64:
                ap.error("Training requires --parent and a positive multiple of 64 decisions")
            torch.set_num_threads(1)
            parent = actor_hash
            # Batch 202 used the frontier-relative motor. Reject ambiguous parent weights.
            if parent != "4538f75904eea585ebbc173938536eb2f6e61054adca88d18e3d32734bcdf2ea":
                manifest = json.loads(args.parent.with_name("manifest.json").read_text())
                if manifest.get("modelSHA256") != parent or manifest.get("traverseInputFrame") != "frontierRelative":
                    raise ValueError("Unknown parent motor coordinate frame")
            source = PPO.load(args.parent, device="cpu")
            device = training_device(args.device, source.policy, rollout=True, batch_size=32, n_envs=1, n_epochs=3)
            practice = Practice(env, cases, args.seed, args.output.with_suffix(".episodes.jsonl"))
            model = PPO.load(args.parent, env=practice, device=device["effective"], seed=args.seed, n_steps=64,
                             batch_size=32, n_epochs=3, learning_rate=.000035, ent_coef=.01, target_kl=.015)
            model.learn(total_timesteps=args.steps)
            export_candidate(model, args.output, parent, args.steps, device)
            print(args.output, flush=True)
        elif args.mode == "local-gate":
            seq = [[c.start, c.target] for c in cases for _ in range(10)]
            evaluate(env, seq, range(500000+100*args.stage, 500000+100*args.stage+len(seq)), args.output, limit, actor_hash)
        else:
            points = json.loads(args.pins.read_text()) if args.pins else []
            pins = sorted((p for p in points if p["scene"] == "Tutorial_01" and p["number"] in (1,2,3,4)),
                          key=lambda p: p["number"])
            if [p["number"] for p in pins] != [1,2,3,4] or len({p["id"] for p in pins}) != 4:
                ap.error("Supply four distinct saved King's Pass pins numbered 1–4")
            seq = list(itertools.permutations(pins)) if args.mode == "orders" else [
                  pair for pair in itertools.permutations(pins, 2) for _ in range(10)]
            base = 610000 if args.mode == "orders" else 600000
            evaluate(env, seq, range(base, base+len(seq)), args.output, limit, actor_hash)
    finally:
        env.close()


if __name__ == "__main__":
    main()
