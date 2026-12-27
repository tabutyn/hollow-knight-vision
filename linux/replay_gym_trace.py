"""Replay recorded HackerGym encoder requests without starting Unity or Steam."""
import argparse
import base64
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import subprocess
import tempfile


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def checked_episodes(rows, target):
    """A reset gets a new encoder, just like HackerGym.reset()."""
    result = []
    for request in rows:
        sample = request["sample"]
        tick = request["ticks"]
        if type(tick) is not int or tick < 0 or type(request["health"]) is not int:
            raise ValueError("Invalid simulation tick or health")
        if tick == 0:
            result.append([])
        if not result or tick != 6 * len(result[-1]):
            raise ValueError(f"Discontinuous six-tick trace at {tick}")
        if request.get("waypoint") != target:
            raise ValueError("Expected the exact canonical exit waypoint")
        prev = request["previous"]
        if len(prev) != 9 or any(type(v) is not int or not 0 <= v < n
                                  for v, n in zip(prev, (3, 3, 2, 2, 2, 2, 2, 2, 2))):
            raise ValueError("Bad previous controls")
        if not all(sample.get(k) for k in ("projectionPixelWidth", "projectionPixelHeight")):
            raise ValueError("Missing projection dimensions")
        result[-1].append(request)
    if not result:
        raise ValueError("Empty trace")
    return result


def replay(vision, library, rows, target):
    labels = library / "world-ground-lines-v2.json"
    connections = library / "atlas-path-connections-v1.json"
    env = {k: v for k, v in os.environ.items() if not k.startswith("HKV_")}
    env.update(HKV_GYM_LABELS=str(labels), HKV_ATLAS_PATH_CONNECTIONS=str(connections),
               HKV_GYM_TRAVERSE_FRAME="1", HKV_GYM_INPUT_FRAME="frontierRelative")
    replies = []
    for seq in checked_episodes(rows, target):
        text = "".join(json.dumps(r, separators=(",", ":"), allow_nan=False) + "\n" for r in seq)
        with tempfile.TemporaryDirectory(prefix="hnv-replay-") as tmp:
            run = subprocess.run([vision, "--hacker-gym-observations", "17", labels],
                                 input=text, env=dict(env, TMPDIR=tmp), text=True,
                                 capture_output=True, timeout=max(60, len(seq)))
        if run.returncode:
            raise RuntimeError("Native replay failed: " + run.stderr[:500])
        for line, req in zip(run.stdout.splitlines(), seq, strict=True):
            row = json.loads(line)
            if "input" in row:
                features = struct.unpack("<828f", base64.b64decode(row["input"], validate=True))
                if not all(map(math.isfinite, features)):
                    raise ValueError(f"Nonfinite observation at tick {req['ticks']}")
            for key in ("pathProgress", "pathAlignment", "waypointDistancePx"):
                if row.get(key) is not None and not math.isfinite(row[key]):
                    raise ValueError(f"Nonfinite {key}")
            replies.append(row)
    return replies


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("trace", type=Path, help="One unmodified JSON encoder request per line")
    ap.add_argument("output", type=Path)
    ap.add_argument("--vision", type=Path, default=Path.home()/".local/bin/hollow-knight-vision")
    ap.add_argument("--root", type=Path, default=Path.home()/".local/share/HNV-Training")
    ap.add_argument("--sha256")
    args = ap.parse_args()
    if args.sha256 and digest(args.trace) != args.sha256:
        raise ValueError("Trace digest mismatch")
    sidecar = args.root / "sidecar"
    lib = args.root / "library"
    hashes = json.loads((sidecar/"contracts/linux-handoff.json").read_bytes())["canonicalMapSHA256"]
    for key, name in (("labels", "world-ground-lines-v2.json"), ("connections", "atlas-path-connections-v1.json")):
        if hashes[key] != digest(lib/name):
            raise ValueError(f"Wrong {name}")
    target = json.loads((sidecar/"route/campaign-courses.json").read_bytes())["entrance"]["target"]
    rows = [json.loads(line) for line in args.trace.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
    replies = replay(args.vision.resolve(), lib, rows, target)
    os.umask(0o077)
    with args.output.open("x") as stream:
        for row in replies:
            stream.write(json.dumps(row, separators=(",", ":"), allow_nan=False) + "\n")
    print(json.dumps(dict(trace=digest(args.trace), output=digest(args.output), frames=len(rows),
                          encoded=sum("input" in r for r in replies),
                          progress=math.fsum(r.get("pathProgress") or 0 for r in replies))))


if __name__ == "__main__":
    main()
