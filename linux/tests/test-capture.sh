#!/usr/bin/env bash
set -euo pipefail
if (( $# == 0 )); then
  echo "Usage: test-capture.sh HOST [HOST_ARGUMENTS...]" >&2
  exit 64
fi
tests_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
cc -Wall -Wextra -Werror "$tests_dir/x11-window.c" -o "$scratch/hollow_knight.x86_64" -lX11

xvfb-run -a -s '-screen 0 1024x768x24' bash -euo pipefail -c '
scratch=$1
shift
"$scratch/hollow_knight.x86_64" >"$scratch/ready" &
fixture=$!
trap "kill $fixture" EXIT
for attempt in {1..50}; do
  if grep -qx ready "$scratch/ready"; then break; fi
  sleep 0.1
done
grep -qx ready "$scratch/ready"
"$@" --probe >"$scratch/probe.json"
"$@" --capture-once "$scratch/frame.bmp" --frames 4 --interval-ms 25 >"$scratch/capture.json"
' _ "$scratch" "$@"

python3 - "$scratch" <<'PY'
import json
from pathlib import Path
import struct
import sys

root = Path(sys.argv[1])
probe = json.loads((root / "probe.json").read_text())
assert probe["ProcessName"] == "hollow_knight.x86_64", probe
assert (probe["ClientWidth"], probe["ClientHeight"]) == (640, 360), probe
capture = json.loads((root / "capture.json").read_text())
assert capture["captureMethod"] == "x11-composite-target", capture
assert capture["slot"]["Published"] == 4, capture
bmp = (root / "frame.bmp").read_bytes()
offset, _, width, height = struct.unpack_from("<Iiii", bmp, 10)
assert (width, abs(height)) == (640, 360), (width, height)

def pixel(x, y):
    row = y if height < 0 else height - 1 - y
    start = offset + (row * width + x) * 4
    return bmp[start:start + 3]

assert pixel(80, 80) == bytes.fromhex("aa4422"), pixel(80, 80).hex()
assert pixel(300, 200) == bytes.fromhex("332211"), pixel(300, 200).hex()
print("PASS Linux captures the game client pixels under an opaque covering window.")
PY

xvfb-run -a -s '-screen 0 1024x768x24' python3 - "$scratch" "$@" <<'PY'
import os
from pathlib import Path
import select
import struct
import subprocess
import sys
import time

fixture = Path(sys.argv[1]) / "hollow_knight.x86_64"
header = struct.Struct("<qqHqi")
frame_size = header.size + 640 * 360 * 4

def start_game():
    process = subprocess.Popen([fixture], stdout=subprocess.PIPE)
    if not select.select([process.stdout], [], [], 5)[0] or process.stdout.readline() != b"ready\n":
        stop(process)
        raise AssertionError("The X11 fixture did not open its window.")
    return process

def stop(process):
    if process is not None and process.poll() is None:
        process.terminate()
        process.wait(timeout=5)

def read_frame(stream, deadline):
    data = bytearray()
    while len(data) < frame_size:
        remaining = deadline - time.monotonic()
        if remaining <= 0 or not select.select([stream], [], [], remaining)[0]:
            raise AssertionError("Timed out waiting for the capture stream.")
        piece = os.read(stream.fileno(), frame_size - len(data))
        if not piece:
            raise AssertionError("The capture stream closed.")
        data.extend(piece)
    return header.unpack_from(data)

first = second = host = None
try:
    first = start_game()
    host = subprocess.Popen([*sys.argv[2:], "--stream-frames"], stdout=subprocess.PIPE)
    original = read_frame(host.stdout, time.monotonic() + 6)
    assert original[4] == first.pid, original
    stop(first)
    second = start_game()
    deadline = time.monotonic() + 6
    while True:
        replacement = read_frame(host.stdout, deadline)
        if replacement[4] == second.pid:
            break
    assert replacement[0] > original[0], (original, replacement)
    reused = "a reused" if replacement[3] == original[3] else "a new"
    print(f"PASS the same capture stream followed a restarted game with {reused} X11 window ID.")
finally:
    stop(host)
    stop(second)
    stop(first)
PY
