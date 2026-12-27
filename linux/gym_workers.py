"""Check a frozen Traverse handoff or collect independent Gymnasium observations."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from datetime import datetime, timezone
import hashlib
import io
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import subprocess
import sys
import tempfile
import time

import numpy as np
from bot_training_ipc import exclusive_file_lock
from hacker_gym import HackerGym, validate_standalone_game
from waypoint_practice import verify_archived_crossing_parent, sha256


def read(path):
    return json.loads(path.read_bytes())


def require(condition, message):
    if not condition:
        raise ValueError(message)


def utc_time(value):
    stamp = datetime.fromisoformat(value)
    if stamp.tzinfo is None:
        raise argparse.ArgumentTypeError("Include the UTC offset or Z in the timestamp")
    return stamp.astimezone(timezone.utc).timestamp()


def wait_for_observations(target, reports):
    # A ready receiver quits after 30 s of inactivity. Include time spent
    # waiting for the slower reset. Never burn an action just to keep it alive.
    earliest = min(row["readyAt"] for row in reports)
    delay = min(target, earliest + 18) - time.time()
    if delay > 0:
        time.sleep(delay)


def checked_game(path, standalone):
    game = path.expanduser().resolve(strict=True)
    if game.is_dir():
        game /= "hollow_knight.x86_64"
    require(game.name == "hollow_knight.x86_64" and game.is_file() and os.access(game, os.X_OK),
            f"Missing executable at {game}")
    root = game.parent
    data = root / "hollow_knight_Data"
    managed = data / "Managed"
    receiver = managed / "Mods/HollowKnightVisionInputReceiver/HollowKnightVisionInputReceiver.dll"
    for file in (root / "UnityPlayer.so", managed / "Assembly-CSharp.dll", managed / "MMHOOK_Assembly-CSharp.dll",
                 managed / "libunityscenerepacker.so", receiver):
        require(file.is_file() and file.stat().st_size > 0, f"Missing game or mod file at {file}")
    with (data / "globalgamemanagers").open("rb") as stream:
        metadata = stream.read(16 * 1024 * 1024)
    require(all(tag + b"\0" in metadata for tag in (b"Hollow Knight", b"1.5.12620", b"6000.0.61f1")),
            "Expected Hollow Knight 1.5.12620 on Unity 6000.0.61f1")
    if standalone:
        validate_standalone_game(game)
        receipt = read(root / "hkv-game-install.json")
        require(receipt.get("installed") is True and receipt.get("steamLibrarySource") is False
                and receipt.get("receiverSHA256") == sha256(receiver),
                "Choose a standalone copy prepared with prepare-modded-game.py")
    return game, sha256(receiver)


def verify(args):
    library = args.root / "library"
    sidecar = args.root / "sidecar"
    contract = read(sidecar / "contracts/linux-handoff.json")
    args.labels = library / "world-ground-lines-v2.json"
    args.connections = library / "atlas-path-connections-v1.json"
    for key, path in (("labels", args.labels), ("connections", args.connections)):
        require(sha256(path) == contract["canonicalMapSHA256"][key], f"Changed route file {path}")
    args.target = read(sidecar / "route/campaign-courses.json")["entrance"]["target"]
    model = contract["models"]["compact_" + args.actor]
    actor = (library / model["directory"]).resolve()
    require(actor.is_relative_to(library.resolve()), "Actor must belong to the isolated library")
    args.parent = actor / "model.zip"
    digest = model["portableModelSHA256"]
    require(sha256(args.parent) == digest and sha256(actor / "runtime-policy.json") == model["runtimePolicySHA256"],
            "Checkpoint or native policy differs from the handoff")
    manifest = read(actor / "manifest.json")
    require(manifest["modelSHA256"] == digest and manifest["traverseInputFrame"] == "frontierRelative",
            "Wrong checkpoint manifest")
    verify_archived_crossing_parent(args, digest, manifest)
    subprocess.run([args.vision, "--hacker-gym-observations", "verify", actor,
                    actor / "runtime-parity-fixture.json"], check=True, stdout=subprocess.DEVNULL, timeout=30)
    args.policy = read(actor / "runtime-policy.json")
    require(args.policy["actionSizes"] == [3, 3, 2, 2, 2, 2, 2, 2, 2], "Unexpected action heads")
    require(args.policy["inputColumns"] == read(sidecar / "contracts/projection.json")["nativeSortedColumns"]
            and len(args.policy["inputColumns"]) == 229, "Unexpected compact projection")
    return digest


def trusted_payload(path, expected, trusted):
    # PPO.load can execute pickled code. The handoff cannot certify itself.
    require(expected == trusted, "Checkpoint does not match the trusted SHA-256")
    payload = path.read_bytes()
    require(hashlib.sha256(payload).hexdigest() == trusted, "Checkpoint changed after verification")
    return payload


def update(args, report, batches, dest):
    """One isolated on-policy PPO update. Only complete, nonterminal segments reach here."""
    import torch
    from stable_baselines3 import PPO
    from stable_baselines3.common.buffers import RolloutBuffer
    from stable_baselines3.common.logger import configure
    from export_bot_policy import write_parity_fixture
    from waypoint_practice import export_candidate

    digest = report["modelSHA256"]
    payload = trusted_payload(args.parent, digest, args.trusted_model_sha256)
    seed = secrets.randbelow(2**31)
    model = PPO.load(io.BytesIO(payload), device="cpu", seed=seed, batch_size=32, n_epochs=3)
    model.set_logger(configure(folder=str(dest.parent), format_strings=[]))
    steps = len(batches[0]["actions"])
    buffer = RolloutBuffer(steps, model.observation_space, model.action_space, device="cpu",
                           gamma=model.gamma, gae_lambda=model.gae_lambda, n_envs=len(batches))
    with torch.no_grad():
        for i, row in enumerate(batches):
            x, actions = row["observations"], row["actions"]
            values, lp, _ = model.policy.evaluate_actions(torch.from_numpy(x), torch.from_numpy(actions))
            np.testing.assert_allclose(lp.numpy(), row["logProb"], atol=2e-5, rtol=1e-6)
            buffer.observations[:, i] = x
            buffer.actions[:, i] = actions
            buffer.values[:, i] = values.flatten().numpy()
            buffer.log_probs[:, i] = lp.numpy()
            buffer.rewards[:, i] = row["rewards"]
        buffer.episode_starts[0] = 1
        buffer.full = True
        tails = torch.from_numpy(np.stack([row["lastObservation"] for row in batches]))
        buffer.compute_returns_and_advantage(model.policy.predict_values(tails), np.zeros(len(batches)))
    old = model.policy.action_net.weight.detach().clone()
    count = steps * len(batches)
    model.rollout_buffer = buffer
    model.num_timesteps += count
    model.train()
    model.policy.set_training_mode(False)
    change = (old - model.policy.action_net.weight.detach()).abs().max().item()
    require(np.isfinite(change) and change > 0 and all(torch.isfinite(p).all() for p in model.policy.parameters()),
            "PPO did not produce a finite updated policy")
    export_candidate(model, dest, digest, count, "cpu", {"synthetic": args.mode == "smoke",
                     "workers": [worker["sha256"] for worker in report.get("workers", [])]})
    restored = PPO.load(dest / "model.zip", device="cpu")
    for a, b in ((model.policy, restored.policy), (model.policy.optimizer, restored.policy.optimizer)):
        torch.testing.assert_close(a.state_dict(), b.state_dict(), rtol=0, atol=0)
    fixture = dest / "runtime-parity-fixture.json"
    write_parity_fixture(model, fixture)
    subprocess.run([args.vision, "--hacker-gym-observations", "verify", dest, fixture],
                   check=True, stdout=subprocess.DEVNULL, timeout=30)
    require(sha256(args.parent) == digest, "Source checkpoint changed")
    return dict(trainingSteps=count, optimizerSeed=seed, maxWeightChange=change, exactReload=True, nativeParity=True,
                candidateSHA256=sha256(dest / "model.zip"))


def simulate(args, report):
    """Use two artificial segments to test the same update path without keeping any weights."""
    act = actor_function(args.policy)
    rng = np.random.default_rng()
    batches = []
    for _ in range(2):
        x = rng.uniform(-1, 1, (33, 828)).astype(np.float32)
        actions, lp = zip(*(act(obs, rng) for obs in x[:-1]))
        batches.append(dict(observations=x[:-1], actions=np.asarray(actions), logProb=lp,
                            rewards=rng.normal(size=32), lastObservation=x[-1]))
    with tempfile.TemporaryDirectory() as directory:
        return update(args, report, batches, Path(directory) / "synthetic")


def actor_function(policy):
    columns = policy["inputColumns"]
    layers = [(np.asarray(layer["weights"], np.float32).reshape(layer["outputSize"], layer["inputSize"]),
               np.asarray(layer["biases"], np.float32), layer["activation"]) for layer in policy["layers"]]

    def act(obs, rng):
        x = obs[columns]
        for weights, bias, activation in layers:
            x = weights @ x + bias
            if activation == "tanh":
                x = np.tanh(x)
        require(x.shape == (20,) and np.isfinite(x).all(), "Invalid actor output")
        action = []
        log_prob = 0.0
        heads = np.split(x.astype(np.float64), np.cumsum(policy["actionSizes"])[:-1])
        for head, u in zip(heads, rng.random(9), strict=True):
            p = np.exp(head - head.max())
            p /= p.sum()
            action.append(min(int(np.searchsorted(p.cumsum(), u, side="right")), len(p) - 1))
            log_prob += np.log(p[action[-1]])
        return action, log_prob
    return act


def worker_game(game, directory):
    """Unity writes unity.lock beside the player even with a private XDG_CONFIG_HOME."""
    directory.mkdir()
    shutil.copy2(game, directory / game.name)
    for item in game.parent.iterdir():
        if item.name in ("hollow_knight_Data", "hkv-game-install.json") or ".so" in item.name:
            (directory / item.name).symlink_to(item)
    return directory / game.name


def collect(args, game, dest):
    # Dispatch each batch concurrently. No worker can finish before all have reset.
    act = actor_function(args.policy)
    start_seed = 800_000_000 + secrets.randbelow(100_000_000)
    lanes = []
    with ExitStack() as stack:
        players = Path(stack.enter_context(tempfile.TemporaryDirectory(dir=args.root, prefix="players-")))
        for slot in range(args.workers):
            player = worker_game(game, players / str(slot))
            env = HackerGym(game=player, vision=args.vision, labels=args.labels, path_connections=args.connections,
                            version=17, traverse_frame=True, traverse_controls=True, motor_frame="frontierRelative",
                            standalone=bool(args.standalone_game), max_steps=1700,
                            deadline=time.monotonic() + 600 + args.interval * (args.steps - 1))
            stack.callback(env.close)
            seed = start_seed + slot
            lanes.append((env, seed, np.random.default_rng(seed + 100_000_000)))
        pool = stack.enter_context(ThreadPoolExecutor(max_workers=args.workers))

        def reset(lane):
            env, seed, _ = lane
            launched = time.time()
            obs, _ = env.reset(seed=seed, options={"waypoint": args.target})
            require(env.path_reachable, "Unreachable exit")
            return obs, dict(episode=env.episode, gamePID=env.worker.pid, encoderPID=env.encoder.pid,
                             resetStartedAt=launched, readyAt=time.time(),
                             gameSeed=seed, actorSeed=seed + 100_000_000, reset=frame_info(env))
        states, reports = zip(*pool.map(reset, lanes))
        for key in ("episode", "gamePID", "encoderPID"):
            require(len({r[key] for r in reports}) == args.workers, f"Repeated {key}")
        require(len({env.directory for env, _, _ in lanes}) == args.workers, "Repeated worker directory")
        history = [[] for _ in lanes]

        def step(i):
            env, _, rng = lanes[i]
            obs = states[i]
            require(env.usable and obs.shape == (828,) and np.isfinite(obs).all(), "Invalid observation")
            before = env.last_frame
            previous_ticks = before["ticks"]
            require(before["gameState"] == "PLAYING" and before["heroAvailable"], "Lost control during probe")
            action, lp = act(obs, rng)
            physical = action.copy()
            if env.mirrored and physical[0]:
                physical[0] = 3 - physical[0]
            started = time.time()
            next_obs, reward, term, trunc, info = env.step(np.asarray(action))
            ended = time.time()
            frame = frame_info(env)
            require(frame["episode"] == reports[i]["episode"] and frame["ticks"] - previous_ticks == 6
                    and info["applied"] == physical, "Episode, timing or physical action mismatch")
            require(np.isfinite(reward) and np.isfinite(next_obs).all(), "Non-finite result")
            history[i].append((obs, action, physical, reward, started, ended, frame["ticks"], lp))
            require(not term and not trunc, f"Early episode end: {info['reason']}")
            return next_obs

        if args.observe_at is not None:
            wait_for_observations(args.observe_at, reports)
        for index in range(args.steps):
            if index and args.interval:
                time.sleep(max(0, last_batch + args.interval - time.monotonic()))
            last_batch = time.monotonic()
            states = list(pool.map(step, range(args.workers)))
        overlap = min(rows[-1][5] for rows in history) - max(rows[0][4] for rows in history)
        require(overlap > 0, "No simultaneous collection interval")
        batches = []
        for i, (rows, report, lane) in enumerate(zip(history, reports, lanes)):
            path = dest / f"worker-{i}.npz"
            keys = ("observations", "actions", "physical", "rewards", "start", "end", "ticks", "logProb")
            arrays = dict(zip(keys, map(np.asarray, zip(*rows)), strict=True))
            require(lane[0].usable, "Missing bootstrap observation")
            batches.append(dict(**arrays, lastObservation=states[i]))
            np.savez_compressed(path, **arrays, lastObservation=states[i])
            report.update(end=frame_info(lane[0]), samples=len(rows), firstStepAt=rows[0][4], lastStepAt=rows[-1][5],
                          file=path.name, sha256=sha256(path))
    return dict(workers=reports, overlapSeconds=overlap, observations=args.steps * args.workers), batches


def frame_info(env):
    frame = env.last_frame
    require(frame["noSave"] is True and frame["invincible"] is False and frame["simulationHz"] == 60,
            "Unexpected save, invincibility or timing state")
    return {key: frame[key] for key in ("episode", "sceneName", "gameState", "heroAvailable", "health", "grounded",
                                        "ticks", "heroX", "heroY", "noSave", "invincible", "simulationHz")}


def main():
    parser = argparse.ArgumentParser(description=__doc__, prog="hnv-training")
    parser.add_argument("--vision", type=Path, required=True, help=argparse.SUPPRESS)
    parser.add_argument("--root", type=Path, required=True, help=argparse.SUPPRESS)
    parser.add_argument("mode", choices=["check", "smoke", "collect", "train"], help="Use desktop to open the private library")
    parser.add_argument("--actor", choices=("wide", "control"), default="wide")
    game = parser.add_mutually_exclusive_group()
    game.add_argument("--steam-game", type=Path, help="Explicit modded Steam game directory or executable")
    game.add_argument("--standalone-game", type=Path, help="Explicit prepared standalone game directory or executable")
    parser.add_argument("--workers", type=int, choices=(1, 2), default=1)
    parser.add_argument("--steps", type=int, default=32, help="Decisions per worker, 1 to 128")
    parser.add_argument("--spawn-at", type=utc_time, help="UTC player launch time, e.g. 2030-01-01T12:00:00Z")
    parser.add_argument("--observe-at", type=utc_time, help="Target first decision time, up to 18s after first reset")
    parser.add_argument("--interval", type=float, default=0, help="Minimum seconds between batches (0 to 18)")
    parser.add_argument("--trusted-model-sha256", help="Independently verified model.zip digest for smoke or train")
    args = parser.parse_args()
    if args.mode in ("smoke", "train"):
        pin = args.trusted_model_sha256 or ""
        if len(pin) != 64 or any(c not in "0123456789abcdef" for c in pin):
            parser.error("Supply --trusted-model-sha256 with the trusted archive's lowercase SHA-256")
    selected = args.steam_game or args.standalone_game
    if args.mode in ("collect", "train") and not selected:
        parser.error("Live work requires --steam-game or --standalone-game. No game will be auto-selected.")
    if not 1 <= args.steps <= 128:
        parser.error("--steps must be between 1 and 128")
    if args.mode == "train" and args.steps % 32:
        parser.error("Use a multiple of 32 steps per worker for PPO")
    if args.spawn_at is not None or args.observe_at is not None or args.interval:
        if args.mode != "collect":
            parser.error("Coordinated timing options apply only to collect")
        if not 0 <= args.interval <= 18:
            parser.error("Use a 0–18 second interval to stay within the receiver idle timeout")
        if args.spawn_at is not None and args.observe_at is not None and args.observe_at <= args.spawn_at:
            parser.error("--observe-at must follow --spawn-at")
    args.root = args.root.resolve()
    report = dict(mode=args.mode, gameLaunched=False, actor=args.actor, campaignAdmission=False)
    if selected:
        executable, receiver = checked_game(selected, bool(args.standalone_game))
        report.update(game=str(executable), receiverSHA256=receiver, standalone=bool(args.standalone_game),
                      gameVersion="1.5.12620", unityVersion="6000.0.61f1")
    report["modelSHA256"] = verify(args)
    if args.mode in ("smoke", "train"):
        require(args.trusted_model_sha256 == report["modelSHA256"], "Untrusted checkpoint")
    if args.mode == "smoke":
        report.update(simulate(args, report))
    if args.mode in ("collect", "train"):
        if args.spawn_at is not None:
            require(args.spawn_at > time.time(), "Scheduled launch has already passed")
            time.sleep(max(0, args.spawn_at - time.time()))
        if args.observe_at is not None:
            require(args.observe_at > time.time(), "Scheduled first decision has already passed")
        report.update(spawnTarget=args.spawn_at, observationTarget=args.observe_at, intervalSeconds=args.interval)
        lock = args.root / "library/bot-v1/gym/worker.lock"
        lock.parent.mkdir(parents=True, exist_ok=True)
        with exclusive_file_lock(lock, wait=False):
            dest = Path(tempfile.mkdtemp(dir=args.root / "runs", prefix="observations-"))
            print(f"Collecting in {dest}", file=sys.stderr, flush=True)
            report.update(route=args.target, groundSHA256=sha256(args.labels),
                          connectionsSHA256=sha256(args.connections), visionSHA256=sha256(args.vision),
                          observationSchema=17, inputFrame="frontierRelative")
            collected, batches = collect(args, executable, dest)
            require(report["groundSHA256"] == sha256(args.labels)
                    and report["connectionsSHA256"] == sha256(args.connections), "Route changed during collection")
            report.update(collected)
            if args.mode == "train":
                report.update(update(args, report, batches, dest / "candidate"))
            report.update(gameLaunched=True, directory=str(dest))
            (dest / "receipt.json").write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    def stop(*_):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM, stop)
    try:
        main()
    except KeyboardInterrupt:
        raise SystemExit(130)
    except (OSError, ValueError, KeyError, RuntimeError, subprocess.SubprocessError) as exc:
        raise SystemExit(f"Training check failed: {exc}")
