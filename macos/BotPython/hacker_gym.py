"""Gymnasium environment backed by one private, no-save Hollow Knight process."""
from __future__ import annotations

import base64
from collections import Counter
from contextlib import suppress
import json
import logging
import math
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid

import gymnasium as gym
import numpy as np
from gymnasium import spaces

from bot_training_ipc import EncoderReplies, UnityStartupWatchdog
from hkv_bot_dataset import ACTION_SIZES, TRAVERSE_ACTION_SIZES, TRAVERSE_ABILITY_BITS, HELD_ATTACK_COST, HISTORY_LENGTH, SCHEMAS
from hkv_bot_dataset import CAMERA_VELOCITY_POLICY_VERSION, camera_motion, finite_number

START = "Tutorial_01"
SUPPORTED_SCENES = {START, "Town", ""}
NEUTRAL = [0, 0, 0, 0]
SPAWN_ATTEMPTS = 3
DAMAGE_COST = 5.0


def validate_standalone_game(game):
    if not sys.platform.startswith("linux"):
        return
    root = Path(game).resolve().parent
    steamapps = root.parent.parent
    steam = root.parent.name == "common" and steamapps.name == "steamapps" and (steamapps / "appmanifest_367520.acf").is_file()
    if not steam:
        try:
            with (root / "hkv-game-install.json").open("rb") as stream:
                data = stream.read(64 * 1024 + 1)
            receipt = json.loads(data) if len(data) <= 64 * 1024 else None
            steam = (isinstance(receipt, dict) and receipt.get("installed") is True
                     and receipt.get("steamLibrarySource") is True)
        except (OSError, ValueError):
            pass
    if steam:
        raise ValueError("This Hollow Knight installation came from Steam. Choose a licensed standalone copy for --standalone.")


def waypoint_contact(frame, target, previous_tick):
    receipt = frame.get("waypointArrival")
    if not isinstance(receipt, dict) or receipt.get("id") != target["id"] or "contact" not in receipt:
        raise RuntimeError("Missing or mismatched Gym waypoint receipt. Update the game receiver.")
    hit = receipt["contact"]
    if hit is None:
        return None
    keys = ("tick", "feetXpx", "feetYpx", "targetXpx", "targetYpx", "distancePx")
    if (not isinstance(hit, dict) or not all(type(hit.get(k)) is int for k in keys)
            or not previous_tick < hit["tick"] <= frame["ticks"]):
        raise RuntimeError("Invalid Gym waypoint contact")
    distance = abs(hit["feetXpx"] - hit["targetXpx"]) + abs(hit["feetYpx"] - hit["targetYpx"])
    if hit["distancePx"] != distance or distance > target["radiusPx"]:
        raise RuntimeError("Inconsistent Gym waypoint contact distance")
    return hit


def ground_start_request(value):
    if value is None:
        return None
    if not isinstance(value, dict) or set(value) - {"x", "floorY", "wallSide"}:
        raise ValueError("Expected ground_start with x, floorY and optional wallSide")
    for key in ("x", "floorY"):
        number = value.get(key)
        if type(number) not in (int, float) or not math.isfinite(number):
            raise ValueError(f"ground_start requires a finite {key}")
    if "wallSide" in value and value["wallSide"] not in ("left", "right"):
        raise ValueError("ground_start wallSide must be left or right")
    return dict(value)


def at_requested_start(frame, requested):
    site = frame.get("groundStart")
    if requested is None:
        return site is None and abs(frame["heroX"] - 34.5) <= .25 and abs(frame["heroY"] - 11.41) <= .5
    if not isinstance(site, dict) or site.get("bodyClear") is not True:
        return False
    wall = requested.get("wallSide")
    values = (site.get("x"), site.get("y"), site.get("floorY"), site.get("requestedX"), site.get("requestedFloorY"))
    if not all(type(v) in (float, int) and math.isfinite(v) for v in values):
        return False
    gap = site.get("wallGap")
    return (site.get("wallSide") == wall and (not wall or type(gap) in (int, float) and .11999 <= gap <= 1.50001)
            and abs(site["requestedX"] - requested["x"]) < .001
            and abs(site["requestedFloorY"] - requested["floorY"]) < .001
            and abs(site["floorY"] - requested["floorY"]) <= .651
            and abs(frame["heroX"] - requested["x"]) <= 3.19
            and abs(frame["heroX"] - site["x"]) < .02 and abs(frame["heroY"] - site["y"]) < .02)


def buttons(action):
    horizontal, aim, jump, attack = action[:4]
    if len(action) not in (4, len(TRAVERSE_ACTION_SIZES)):
        raise ValueError("Unsupported motor action width")
    return ((0, 1, 2)[horizontal] | (0, 8, 4)[aim] | jump * 32 | attack * 64
            | sum(bit for held, bit in zip(action[4:], TRAVERSE_ABILITY_BITS) if held))


def save_json(path, data):
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(data, allow_nan=False) + "\n")
    temporary.replace(path)


class Dwell:
    """Count consecutive decisions within a small area without a productive interaction."""
    def __init__(self, x, y):
        self.x, self.y = x, y
        self.steps = 0
        self.longest = 0

    def advance(self, x, y, productive):
        if productive or math.hypot(x - self.x, y - self.y) >= 1.5:
            self.steps = 0
            self.x, self.y = x, y
        else:
            self.steps += 1
            self.longest = max(self.longest, self.steps)
        return self.steps


class EpisodeScore:
    """Score measured progress on the Atlas path and gameplay outcomes."""
    def __init__(self, start):
        self.dwell = Dwell(start["heroX"], start["heroY"])
        self.start = start["heroX"]
        self.cells = {self.cell(start)}
        self.best_x = self.start
        self.damage = 0
        self.geo = start.get("geo", 0)
        self.geo_earned = self.deposit_hits = self.deposits_mined = 0
        self.enemy_outcome = (start.get("actors") or {}).get("enemyOutcomes")
        self.blue_outcome = start.get("blueHealthOutcomes")
        self.blue_gained = 0
        self.enemy_damage = self.enemy_kills = 0
        self.last_progress = 0
        self.path_progress = 0.0
        self.path_samples = 0
        self.path_alignment = 0.0
        self.path_alignment_samples = 0
        self.last_activity = 0
        # Historical report field; arriving in a scene does not mark completion.
        self.completed = False
        self.attack_down = False
        self.held_attack_decisions = 0
        self.previous_camera = self.camera_sample(start)
        self.previous_ground = bool(start.get("grounded"))
        self.previous_jump = False
        self.flat_jump_ticks = self.held_jump_flat_decisions = 0
        self.longest_flat_jump_ticks = 0
        self.jump_hold_cost = self.total_jump_hold_cost = 0.

    @staticmethod
    def camera_sample(frame):
        w, h = frame.get("projectionPixelWidth"), frame.get("projectionPixelHeight")
        sx, sy = frame.get("pixelsPerWorldUnitX"), frame.get("pixelsPerWorldUnitY")
        x, y, ticks = frame.get("cameraX"), frame.get("cameraY"), frame.get("ticks")
        if (not frame.get("cameraAvailable") or not frame.get("heroAvailable") or frame.get("gameState") != "PLAYING"
                or not all(finite_number(v) for v in (w, h, sx, sy, x, y, ticks)) or min(w, h, sx, sy) <= 0
                or abs(sx / sy - 1) >= .02):
            return None
        return dict(space=frame["sceneName"], x=x - w / (2*sx), y=y - h / (2*sy), width=w/sx), ticks / 60

    def score_held_jump(self, frame, jump_down):
        current = self.camera_sample(frame)
        motion = camera_motion(current, self.previous_camera)
        continuous = (jump_down and self.previous_jump and self.previous_ground and frame.get("grounded")
                      and motion is not None and abs(motion[1]) <= .02)
        elapsed = round((current[1] - self.previous_camera[1]) * 60) if continuous else 0
        old = self.flat_jump_ticks
        self.flat_jump_ticks = old + elapsed if continuous else 0
        self.longest_flat_jump_ticks = max(self.flat_jump_ticks, self.longest_flat_jump_ticks)
        # Charge only the time past a 0.4 s grace period, at 0.15 reward per 0.1 s.
        charged = max(0, self.flat_jump_ticks - 24) - max(0, old - 24) if continuous else 0
        self.jump_hold_cost = charged * .025
        self.total_jump_hold_cost += self.jump_hold_cost
        self.held_jump_flat_decisions += int(charged > 0)
        self.previous_jump, self.previous_ground, self.previous_camera = jump_down, bool(frame.get("grounded")), current
        return self.jump_hold_cost

    @staticmethod
    def cell(frame):
        return math.floor(frame["heroX"] / 4), math.floor(frame["heroY"] / 4)

    def advance(self, frame, path_progress=None, path_alignment=None, *, attack_down=False, jump_down=False):
        reward = -0.015 - self.score_held_jump(frame, jump_down)
        if attack_down and self.attack_down:
            reward -= HELD_ATTACK_COST
            self.held_attack_decisions += 1
        self.attack_down = attack_down
        if path_progress is not None:
            if isinstance(path_progress, bool) or not isinstance(path_progress, (float, int)) or not math.isfinite(path_progress) or not 0 <= path_progress <= 100:
                raise ValueError("Invalid Atlas path progress")
            self.path_samples += 1
            self.path_progress += path_progress
            if path_progress > 0:
                self.last_progress = frame["step"]
                reward += path_progress
        if path_alignment is not None:
            if isinstance(path_alignment, bool) or not isinstance(path_alignment, (float, int)) or not math.isfinite(path_alignment) or not -3 <= path_alignment <= 3:
                raise ValueError("Invalid Atlas path alignment")
            self.path_alignment += path_alignment
            self.path_alignment_samples += 1
            reward += 0.5 * path_alignment
        damage = frame["damage"] - self.damage
        if damage < 0:
            raise ValueError("Damage counter regressed")
        self.damage += damage
        reward -= DAMAGE_COST * damage
        geo = frame.get("geo", self.geo)
        earned = max(0, geo - self.geo)
        self.geo, self.geo_earned = geo, self.geo_earned + earned
        hits, mined = frame.get("depositHits", self.deposit_hits), frame.get("depositsMined", self.deposits_mined)
        if hits < self.deposit_hits or mined < self.deposits_mined:
            raise ValueError("Deposit outcome counter regressed")
        productive = hits > self.deposit_hits or earned > 0
        if productive:
            self.last_activity = frame["step"]
        reward += 0.25 * (hits - self.deposit_hits) + 1.5 * (mined - self.deposits_mined) + 0.04 * earned
        self.deposit_hits, self.deposits_mined = hits, mined
        blue = frame.get("blueHealthOutcomes")
        if blue is not None and (not isinstance(blue.get("epoch"), str) or not blue["epoch"]
                                 or type(blue.get("gained")) is not int or blue["gained"] < 0):
            raise ValueError("Invalid blue health outcome counter")
        if blue and self.blue_outcome and blue["epoch"] == self.blue_outcome["epoch"]:
            if blue["gained"] < self.blue_outcome["gained"]:
                raise ValueError("Blue health outcome counter regressed")
            gained = blue["gained"] - self.blue_outcome["gained"]
            self.blue_gained += gained
            reward += 1.0 * gained
            productive = productive or gained > 0
        self.blue_outcome = blue
        combat = (frame.get("actors") or {}).get("enemyOutcomes")
        if combat and self.enemy_outcome and combat["epoch"] == self.enemy_outcome["epoch"]:
            dealt = max(0, combat["damage"] - self.enemy_outcome["damage"])
            kills = max(0, combat["kills"] - self.enemy_outcome["kills"])
            self.enemy_damage += dealt
            self.enemy_kills += kills
            reward += 0.03 * dealt + 1.25 * kills
            productive = productive or dealt > 0 or kills > 0
            if kills:
                self.last_activity = frame["step"]
        self.enemy_outcome = combat
        scene = frame["sceneName"]
        reason = ""
        if frame["health"] <= 0:
            reason, reward = "death", reward - 10
        elif scene == START and frame["heroAvailable"] and frame["grounded"] and not damage:
            cell = self.cell(frame)
            if cell not in self.cells:
                self.cells.add(cell)
            self.best_x = max(self.best_x, frame["heroX"])
        elif scene not in SUPPORTED_SCENES:
            reason = "unexpected-scene"
        if scene == START and frame["heroAvailable"]:
            self.dwell.advance(frame["heroX"], frame["heroY"], productive or (path_progress is not None and path_progress > 0))
        return reward, reason

    def metrics(self):
        return dict(pathProgress=round(self.path_progress, 6), pathSamples=self.path_samples,
                    pathAlignment=round(self.path_alignment, 6), pathAlignmentSamples=self.path_alignment_samples,
                    new_cells=len(self.cells) - 1, longestDwellDecisions=self.dwell.longest, damage=self.damage, completed=self.completed,
                    geoEarned=self.geo_earned, depositHits=self.deposit_hits, depositsMined=self.deposits_mined,
                    enemyKills=self.enemy_kills, enemyDamage=self.enemy_damage, blueHealthGained=self.blue_gained,
                    heldAttackDecisions=self.held_attack_decisions,
                    heldJumpFlatDecisions=self.held_jump_flat_decisions, longestFlatJumpTicks=self.longest_flat_jump_ticks,
                    heldJumpPenalty=round(self.total_jump_hold_cost, 6),
                    rightward_distance=round(self.best_x - self.start, 2))


def gameplay_localizer_arguments(crawlid=None, knight=None, deposit=None):
    overrides = [crawlid, knight, deposit]
    while overrides and overrides[-1] is None:
        overrides.pop()
    return [path or "-" for path in overrides]


def add_gameplay_arguments(parser):
    linux = sys.platform.startswith("linux")
    if os.name == "nt" or linux:
        parser.add_argument("--knight-localizer", type=lambda value: Path(value).resolve(),
                            help="ONNX Knight localizer run directory or actor calibration JSON for Gameplay.")
    if linux:
        parser.add_argument("--mesa-software", action="store_true",
                            help="Use the Mesa software renderer for the Linux Gameplay game worker.")


def linux_gameplay_renderer(domain, mesa_software=False):
    if domain == "gameplay" and sys.platform.startswith("linux"):
        if mesa_software or os.environ.get("LIBGL_ALWAYS_SOFTWARE", "").lower() in ("1", "true"):
            return "mesa-software"
    return None


class HackerGym(gym.Env):
    metadata = {"render_modes": []}

    def __init__(self, *, game, vision, labels, version, domain="hacker", supports_masked=False, max_steps=1200, stall_steps=100, deadline=math.inf,
                 visual_confirmation=None, training_render_hz=60, knight_confirmation=None, deposit_confirmation=None,
                 path_connections=None, exit_path_objective=None, visual_support_root=None, traverse_controls=False,
                 traverse_frame=False, evaluation_actor=None, motor_frame="routeRelative", standalone=False,
                 mesa_software=False):
        if training_render_hz not in (60, 120):
            raise ValueError("Training render rate must be 60 or 120 Hz")
        self.training_render_hz = training_render_hz
        self.game, self.vision, self.labels = map(Path, (game, vision, labels))
        self.standalone = standalone
        self.game_launched = False
        if standalone:
            validate_standalone_game(self.game)
        self.version, self.max_steps, self.stall_steps = version, max_steps, stall_steps
        if domain not in ("gameplay", "hacker"):
            raise ValueError("Unknown bot domain")
        self.domain, self.supports_masked = domain, supports_masked
        self.mesa_software = mesa_software
        self.visual_confirmation = visual_confirmation
        self.knight_confirmation = knight_confirmation
        self.deposit_confirmation = deposit_confirmation
        self.visual_support_root = visual_support_root
        self.path_connections = Path(path_connections) if path_connections is not None else None
        if exit_path_objective is not None and (len(exit_path_objective) != 2 or not all(math.isfinite(v) for v in exit_path_objective)):
            raise ValueError("Invalid fixed exit objective")
        self.exit_path_objective = exit_path_objective
        if traverse_frame and (version not in (14, CAMERA_VELOCITY_POLICY_VERSION) or domain != "hacker" or not traverse_controls):
            raise ValueError("The Traverse frame requires a supported nine-control Hacker motor")
        self.traverse_frame = traverse_frame
        self.waypoint = self.waypoint_radius = None
        if motor_frame not in ("routeRelative", "frontierRelative") or (not traverse_frame and motor_frame != "routeRelative"):
            raise ValueError("Invalid Gym motor coordinate frame")
        self.motor_frame = motor_frame
        if evaluation_actor is not None and not traverse_frame:
            raise ValueError("A native evaluation actor requires the Traverse coordinate frame")
        self.evaluation_actor = evaluation_actor
        self.evaluation_action = None
        self.mirrored = self.frontier = False
        self.deadline = deadline
        self.action_space = spaces.MultiDiscrete(TRAVERSE_ACTION_SIZES if traverse_controls else ACTION_SIZES)
        self.neutral = [0] * len(self.action_space.nvec)
        self.observation_space = spaces.Box(-4, 4, (len(SCHEMAS[version]) * HISTORY_LENGTH,), np.float32)
        self.worker = self.encoder = self.temp = None
        self.encoder_replies = EncoderReplies()
        self.last_frame = None
        self.last_control_gap = 0
        self.path_progress = None
        self.path_alignment = None

    def _receive(self, step):
        path = self.directory / "reply.json"
        failed = self.directory / "error.txt"
        log = self.directory / "unity.log"
        started = time.monotonic()
        startup = UnityStartupWatchdog(started, self.deadline) if step == 0 else None
        loading_room = (self.last_frame or {}).get("gameState") in ("EXITING_LEVEL", "ENTERING_LEVEL")
        limit = min(self.deadline, started + (60 if loading_room else 12))
        payload = None
        while True:
            try:
                if payload is None:
                    payload = path.read_bytes()
                path.unlink(missing_ok=True)
            except FileNotFoundError:
                pass
            except PermissionError:
                # Windows can briefly deny opening or removing a newly published reply.
                if os.name != "nt":
                    raise
            else:
                break
            if failed.exists():
                raise RuntimeError(failed.read_text()[:1500])
            now = time.monotonic()
            if startup:
                limit = startup.limit(log, now)
            code = self.worker.poll()
            if code is not None or now >= limit:
                debug = ""
                if log.exists():
                    with log.open("rb") as stream:
                        stream.seek(max(0, stream.seek(0, 2) - 800))
                        debug = stream.read().decode(errors="replace")
                idle = f", log idle {now - startup.last_progress:.1f}s" if startup else ""
                raise TimeoutError(f"Game worker stopped responding at step {step} after {now - started:.1f}s"
                                   f" (exit {code}{idle}). {debug}")
            time.sleep(0.006 if step else 0.05)
        frame = json.loads(payload)
        if (frame["step"] != step or frame["episode"] != self.episode
                or frame.get("noSave") is not True or frame.get("invincible") is not False):
            raise RuntimeError("Invalid worker, sequence, save or damage state")
        if step == 0 and "renderHz" not in frame and "simulationHz" not in frame:
            # Earlier receivers always use 60 Hz and ignore the optional display-rate request.
            self.render_hz = 60
        if (frame.get("renderHz", 60) != self.render_hz or frame.get("simulationHz", 60) != 60):
            raise RuntimeError("The installed Gym receiver did not preserve the requested simulation timing")
        if step and not self.last_frame["ticks"] < frame["ticks"] <= self.last_frame["ticks"] + 6:
            raise RuntimeError("Simulation clock lost synchronization")
        self.last_frame = frame
        return frame

    def _encode(self, frame, previous):
        if self.domain == "gameplay":
            message = dict(ticks=frame["ticks"], previous=previous, width=frame["pixelWidth"], height=frame["pixelHeight"], sample=frame)
        else:
            message = dict(sample=frame, ticks=frame["ticks"], health=frame["health"], previous=previous)
        if self.waypoint is not None:
            message["waypoint"] = self.waypoint
        try:
            line = self.encoder_replies.request(self.encoder, json.dumps(message).encode() + b"\n",
                                                timeout=45 if frame["step"] == 0 else 12)
        except TimeoutError:
            raise TimeoutError(f"{self.domain} observation encoder timed out") from None
        if not line:
            raise RuntimeError(f"Installed Vision exited before encoding the {self.domain} frame")
        result = json.loads(line)
        self.waypoint_radius = result.get("waypointRadiusPx")
        self.at_waypoint = result.get("groundedAtWaypoint", False)
        self.waypoint_distance = result.get("waypointDistancePx")
        self.decoder_sampling = result.get("decoderSampling")
        self.has_navigation_position = result.get("hasNavigationPosition")
        if self.traverse_frame and "input" in result and type(result.get("mirrored")) is not bool:
            raise RuntimeError("Gym encoder does not support the Traverse coordinate frame")
        self.mirrored = result.get("mirrored", False)
        self.frontier = result.get("frontier", False)
        if self.evaluation_actor is not None:
            self.evaluation_action = None
            if "input" in result:
                physical = np.asarray(result.get("physicalAction", []))
                if physical.dtype.kind not in "iu" or not self.action_space.contains(physical):
                    raise RuntimeError("Gym encoder did not return a valid native Traverse action")
                self.evaluation_action = physical.copy()
                if self.mirrored and physical[0]:
                    self.evaluation_action[0] = 3 - physical[0]
        self.path_progress = result.get("pathProgress")
        self.path_alignment = result.get("pathAlignment")
        self.path_reachable = result.get("pathReachable", False)
        self.issues = result["issues"]
        self.usable = "input" in result
        if self.domain == "gameplay":
            self.perception["frames"] += 1
            self.perception["usable"] += self.usable
            self.perception["floorFrames"] += result.get("floors", 0) > 0
            self.perception["wallFrames"] += result.get("walls", 0) > 0
            self.perception["atlasFrames"] += bool(result.get("atlas"))
            self.perception["weakKnightCorrections"] += bool(result.get("weakKnightCorrection"))
            self.perception["trainedCrawlidFrames"] += bool(result.get("crawlidLocalizerActive"))
            self.perception["trainedKnightFrames"] += bool(result.get("knightLocalizerActive"))
            self.perception["trainedDepositFrames"] += bool(result.get("depositLocalizerActive"))
            self.perception["healthFrames"] += bool(result.get("healthKnown"))
            if "visibleMasks" in result:
                self.perception["correctHealth"] += result["visibleMasks"] == frame["health"]
            if result.get("knight", "missing") == "missing" and "knightConfidence" in result:
                confidence = result["knightConfidence"]
                self.perception["weakKnightCandidate"] += 0.2 <= confidence < 0.5
            self.perception[result.get("knight", "missing")] += 1
            self.perception.update(self.issues)
        if "input" not in result:
            self.issues = self.issues or ["history-unavailable"]
            return np.zeros(self.observation_space.shape, np.float32)
        values = np.frombuffer(base64.b64decode(result["input"], validate=True), dtype="<f4").copy()
        if self.version == 1 and values.size == len(SCHEMAS[2]) * HISTORY_LENGTH:
            values = values.reshape(HISTORY_LENGTH, -1)[:, :len(SCHEMAS[1])].ravel()
        if not self.observation_space.contains(values):
            raise ValueError("Native encoder returned incompatible features")
        if self.domain == "gameplay" and result.get("knight") in ("visual", "visual-predicted"):
            # Audit the finished native observation against the mod. These counters
            # never enter the policy's inputs or change an action.
            hero = (frame.get("actors") or {}).get("hero")
            if hero and hero.get("height", 0) > 0:
                width, height = frame["pixelWidth"], frame["pixelHeight"]
                x, y = values[-len(SCHEMAS[self.version]):][:2] * width
                within = math.hypot(x - hero["screenX"], y - hero["screenY"]) <= hero["height"]
                source = "measuredKnight" if result["knight"] == "visual" else "predictedKnight"
                self.perception[source + ("WithinHeight" if within else "OutsideHeight")] += 1
                if not within and 0 <= x <= width * .27 and height * .8 <= y <= height:
                    self.perception["farKnightInHUDCorner"] += 1
        return values

    def _waypoint(self, point):
        if point is None:
            return None
        if self.domain != "hacker" or self.exit_path_objective is not None:
            raise ValueError("Waypoint practice requires Hacker mode and a single Atlas objective")
        if (not isinstance(point, dict) or point.get("scene") != START or type(point.get("number")) is not int
                or not isinstance(point.get("world"), (tuple, list)) or len(point["world"]) != 2
                or not all(type(v) in (float, int) and math.isfinite(v) for v in point["world"])):
            raise ValueError("Expected a saved King's Pass Atlas waypoint")
        return dict(id=str(uuid.UUID(point["id"])), scene=START, number=point["number"], world=list(point["world"]))

    def retarget(self, point):
        if self.last_frame is None or self.last_frame["health"] <= 0 or self.last_frame["sceneName"] != START:
            raise ValueError("A waypoint handoff requires a living Knight in King's Pass")
        self.waypoint = self._waypoint(point)
        self.ended = False
        self.missing_steps = 0
        self.last_control_gap = self.last_frame["step"]
        return self._encode(self.last_frame, self.neutral)

    def reset(self, *, seed=None, options=None):
        super().reset(seed=seed)
        self.ended = False
        self.missing_steps = 0
        self.last_control_gap = 0
        self.perception = Counter()
        self.close()
        self.waypoint = self._waypoint((options or {}).get("waypoint"))
        ground_start = ground_start_request((options or {}).get("ground_start"))
        seed_range = (100_000, 1_000_000) if ground_start else (0, 2**31 - 1)
        episode_seed = int(self.np_random.integers(*seed_range) if seed is None else seed % (2**31))
        if ground_start and not 100_000 <= episode_seed < 1_000_000:
            raise ValueError("Alternate ground starts are limited to training seeds")
        preferred_render_hz = (options or {}).get("render_hz", self.training_render_hz)
        if preferred_render_hz not in (60, 120):
            raise ValueError("Training render rate must be 60 or 120 Hz")
        # Verification starts always use the reference display rate.
        render_hz = preferred_render_hz if 100_000 <= episode_seed < 1_000_000 else 60
        try:
            for attempt in range(1, SPAWN_ATTEMPTS + 1):
                if ground_start is None:
                    self._launch_episode(episode_seed, render_hz)
                else:
                    self._launch_episode(episode_seed, render_hz, ground_start)
                frame = self._receive(0)
                if (frame["sceneName"] == START and frame["gameState"] == "PLAYING"
                        and frame["heroAvailable"] and frame["grounded"] and frame["ticks"] == 0
                        and frame["damage"] == 0 and frame["health"] == 5
                        and at_requested_start(frame, ground_start)):
                    break
                fields = ("sceneName", "gameState", "heroAvailable", "grounded", "heroX", "heroY",
                          "health", "damage", "ticks")
                details = {key: frame[key] for key in fields}
                message = (f"Worker did not reach a fresh King's Pass spawn for seed {episode_seed} "
                           f"at {self.render_hz} Hz (attempt {attempt}/{SPAWN_ATTEMPTS}). Observed {details}.")
                if attempt == SPAWN_ATTEMPTS or time.monotonic() >= self.deadline:
                    raise RuntimeError(message)
                logging.getLogger(__name__).warning("%s Relaunching with the same seed.", message)
                self.close()

            self.score = EpisodeScore(frame)
            obs = self._encode(frame, self.neutral)
            if self.exit_path_objective is not None and not self.path_reachable:
                raise RuntimeError("The fixed King’s Pass exit objective is not reachable on the authored Atlas path")
            if not self.usable and self.domain == "hacker":
                raise RuntimeError(f"Opening Hacker observation unusable: {self.issues}")
            info = self.score.metrics()
            if ground_start:
                info["groundStart"] = frame["groundStart"]
            return obs, info
        except BaseException:
            self.close()
            raise

    def _launch_episode(self, seed, render_hz, ground_start=None):
        self.temp = tempfile.TemporaryDirectory(prefix="hkv-gym-")
        self.directory = Path(self.temp.name)
        self.episode = str(uuid.uuid4())
        self.render_hz = render_hz
        # Gameplay needs RGB frames. Hacker uses authored terrain and mod positions.
        visual = self.domain == "gameplay"
        config = dict(episode=self.episode, domain=self.domain, policyDomain=self.domain, seed=seed, renderHz=render_hz)
        if ground_start is not None:
            config["groundStart"] = ground_start
        save_json(self.directory / "episode.json", config)
        encoder_args = ([self.vision, "--gameplay-gym-observations", str(self.version), self.directory / "frame.rgb",
                         str(self.supports_masked).lower()] if visual else
                        [self.vision, "--hacker-gym-observations", str(self.version), self.labels])
        if visual:
            encoder_args.extend(gameplay_localizer_arguments(self.visual_confirmation, self.knight_confirmation,
                                                             self.deposit_confirmation))
        encoder_temp = self.directory / "encoder-tmp"
        encoder_temp.mkdir()
        encoder_env = dict(os.environ, TMPDIR=str(encoder_temp), HKV_GYM_LABELS=str(self.labels))
        for key in ("HKV_GYM_EXIT_X", "HKV_GYM_EXIT_Y", "HKV_GYM_FRONTIERS", "HKV_GYM_TRAVERSE_FRAME",
                    "HKV_GYM_EVALUATION_ACTOR", "HKV_GYM_EVALUATION_SEED", "HKV_GYM_INPUT_FRAME"):
            encoder_env.pop(key, None)
        if self.traverse_frame:
            encoder_env["HKV_GYM_TRAVERSE_FRAME"] = "1"
            encoder_env["HKV_GYM_INPUT_FRAME"] = self.motor_frame
        if self.evaluation_actor is not None:
            encoder_env.update(HKV_GYM_EVALUATION_ACTOR=str(self.evaluation_actor), HKV_GYM_EVALUATION_SEED=str(seed))
        if self.visual_support_root is not None:
            encoder_env["HKV_GYM_VISUAL_SUPPORT_ROOT"] = str(self.visual_support_root)
        if self.path_connections is not None:
            encoder_env["HKV_ATLAS_PATH_CONNECTIONS"] = str(self.path_connections)
        if self.exit_path_objective is not None:
            encoder_env.update(HKV_GYM_EXIT_X=str(self.exit_path_objective[0]), HKV_GYM_EXIT_Y=str(self.exit_path_objective[1]))
        worker_env = dict(os.environ, HKV_GYM_DIRECTORY=str(self.directory))
        linux = sys.platform.startswith("linux")
        if linux:
            # Keep Unity settings and saves private even before the receiver
            # can set its no-save flags.
            config_home = self.directory / "unity-config"
            config_home.mkdir()
            worker_env["XDG_CONFIG_HOME"] = str(config_home)
            self._initialize_linux_language(config_home)
            if linux_gameplay_renderer(self.domain, self.mesa_software) == "mesa-software":
                worker_env["LIBGL_ALWAYS_SOFTWARE"] = "1"
        if self.standalone:
            for variable in ("SteamAppId", "SteamGameId", "SteamOverlayGameId", "STEAM_COMPAT_APP_ID",
                             "STEAM_COMPAT_DATA_PATH", "STEAM_COMPAT_CLIENT_INSTALL_PATH"):
                worker_env.pop(variable, None)
        else:
            worker_env.update(SteamAppId="367520", SteamGameId="367520")
        self.encoder = subprocess.Popen(encoder_args, env=encoder_env, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        game_options = ["-batchmode", *([] if visual else ["-nographics"])]
        self.worker = subprocess.Popen([self.game, *game_options, "-screen-width", "960",
            "-screen-height", "540", "-logFile", self.directory / "unity.log"],
            cwd=self.game.parent if os.name == "nt" or linux else self.directory, env=worker_env,
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.game_launched = True

    def _initialize_linux_language(self, config_home):
        # The uninitialized game asks for a language before the mod loader can
        # start. Seed only these preferences, without copying any saved state.
        languages = dict(en="EN", es="ES", fr="FR", it="IT", ja="JA", ko="KO", ru="RU", de="DE",
                         **{"pt-BR": "PT", "zh-Hans": "ZH", "zh-Hant": "ZH_TW"})
        selected = "en"
        if self.visual_support_root is not None:
            setting = Path(self.visual_support_root) / "initialization-language-v1.txt"
            if setting.is_file():
                selected = setting.read_text(encoding="utf-8-sig").strip()
        code = base64.b64encode(languages.get(selected, "EN").encode("ascii")).decode("ascii")
        preferences = (
            '<unity_prefs version_major="1" version_minor="1">\n'
            '  <pref name="GameLangSet" type="int">1</pref>\n'
            f'  <pref name="M2H_lastLanguage" type="string">{code}</pref>\n'
            '</unity_prefs>\n'
        )
        # Unity may select its early bootstrap company and product names before
        # discovering the final game identity.
        for name in ("Team Cherry/Hollow Knight", "unknown/unknown"):
            destination = config_home / "unity3d" / name
            destination.mkdir(parents=True)
            (destination / "prefs").write_text(preferences, encoding="utf-8")

    def step(self, action):
        if self.last_frame is None or self.ended or not self.action_space.contains(action):
            raise ValueError("Expected a reset environment and a valid bot action")
        applied = list(map(int, action)) if self.usable else self.neutral
        if self.traverse_frame and self.mirrored and applied[0]:
            applied[0] = 3 - applied[0]
        step = self.last_frame["step"] + 1
        request = dict(episode=self.episode, step=step, ticks=6, buttons=buttons(applied))
        if self.waypoint is not None and self.waypoint_radius is not None:
            x, y = self.waypoint["world"]
            request["waypointArrival"] = dict(id=self.waypoint["id"], scene=self.waypoint["scene"], x=x, y=y,
                                               radiusPx=self.waypoint_radius)
        previous_frame = self.last_frame
        save_json(self.directory / "request.json", request)
        frame = self._receive(step)
        contact = None
        if "waypointArrival" in request:
            contact = waypoint_contact(frame, request["waypointArrival"], previous_frame["ticks"])
        obs = self._encode(frame, applied)
        reward, reason = self.score.advance(frame, self.path_progress if self.usable else None,
                                            self.path_alignment if self.usable else None, attack_down=bool(applied[3]),
                                            jump_down=bool(applied[2]))
        if self.waypoint is not None:
            # Route progress is paid by the native graph only for newly covered ground.
            reward = -0.015 + (self.path_progress or 0) - DAMAGE_COST * (frame["damage"] - previous_frame["damage"]) - self.score.jump_hold_cost
            if frame["health"] <= 0:
                reward -= 10
            elif contact is not None and frame["sceneName"] == self.waypoint["scene"]:
                reward += 12
                reason = "waypoint-arrived"
        playable = frame["gameState"] == "PLAYING" and frame["heroAvailable"]
        if not playable:
            self.last_control_gap = step
        self.missing_steps = self.missing_steps + 1 if playable and not self.usable else 0
        if not reason:
            if self.missing_steps >= self.stall_steps:
                reason = "observation-gap"
            elif playable and step - max(self.score.last_progress, self.score.last_activity,
                                         self.last_control_gap) >= self.stall_steps:
                reason = "stalled"
            elif step >= self.max_steps:
                reason = "time-limit"
        self.ended = bool(reason)
        info = dict(**self.score.metrics(), reason=reason, applied=applied, issues=self.issues)
        if self.waypoint is not None:
            info["waypointContact"] = contact
        terminal = reason in ("waypoint-arrived", "death")
        return obs, reward, terminal, bool(reason and not terminal), info

    def close(self):
        for process in (self.encoder, self.worker):
            if process is None:
                continue
            if process.stdin:
                with suppress(BrokenPipeError):
                    process.stdin.close()
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=4)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            if process.stdout:
                process.stdout.close()
        self.worker = self.encoder = self.last_frame = None
        self.encoder_replies.close()
        if self.temp is not None:
            self.temp.cleanup()
            self.temp = None
