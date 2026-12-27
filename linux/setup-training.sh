#!/usr/bin/env bash
set -euo pipefail

scripts=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
bot_requirements="$scripts/BotPython/requirements.txt"
detector_requirements="$scripts/TrainingPython/requirements-onnx.txt"
if [[ ! -f "$bot_requirements" ]]; then
  bot_requirements="$scripts/../macos/BotPython/requirements.txt"
  detector_requirements="$scripts/../windows/TrainingPython/requirements-windows.txt"
fi
data_home=${XDG_DATA_HOME:-}
[[ "$data_home" = /* ]] || data_home="$HOME/.local/share"
runtime=$(realpath -m -- "${HKV_TRAINING_ENV:-"$data_home/HollowKnightVision/training-v1/runtime/linux"}")
python=${HKV_TRAINING_PYTHON:-3.12}
uv=${UV:-uv}

selected_bot() {
  local selected
  selected=$(readlink -e -- "$runtime/bot-active" || true)
  if [[ -n "$selected" && -x "$selected/bin/python" ]]; then
    printf '%s\n' "$selected"
  else
    printf '%s\n' "$runtime/bot"
  fi
}

mode=${1:-all}
case "$mode" in
  --bot-python)
    interpreter="$(selected_bot)/bin/python"
    if [[ ! -x "$interpreter" ]]; then
      echo "No bot training runtime found. Run setup-training.sh bot." >&2
      exit 1
    fi
    printf '%s\n' "$interpreter"
    exit
    ;;
  all|bot|detector) ;;
  *) echo "Usage: setup-training.sh [bot|detector|--bot-python]" >&2; exit 64 ;;
esac

mkdir -p -- "$runtime"
exec 9>"$runtime/setup.lock"
flock 9

setup_trainer() {
  local environment=$1 backend=$2
  shift 2
  "$uv" venv --allow-existing --python "$python" "$environment" &&
  "$uv" pip install --python "$environment/bin/python" --torch-backend "$backend" "$@" &&
  "$uv" pip check --python "$environment/bin/python"
}

qualify_bot() {
  "$1/bin/python" -B "$scripts/probe-bot-runtime.py" --backend "$2"
}

install_bot() {
  local backend=$1 candidate choice current
  current=$(selected_bot)
  for candidate in "$current" "$runtime/bot"; do
    if [[ -x "$candidate/bin/python" ]] && qualify_bot "$candidate" "$backend" >/dev/null 2>&1 &&
        "$uv" pip check --python "$candidate/bin/python"; then
      break
    fi
    candidate=
  done
  if [[ -z "$candidate" ]]; then
    mkdir -p -- "$runtime/bot-runtimes" || return 1
    candidate=$(mktemp -d "$runtime/bot-runtimes/$backend.XXXXXX") || return 1
    if ! setup_trainer "$candidate" "$backend" 'torch==2.8.0' -r "$bot_requirements" ||
        ! qualify_bot "$candidate" "$backend"; then
      rm -rf -- "$candidate"
      return 1
    fi
  fi
  choice=$(mktemp -d "$runtime/.bot-selection.XXXXXX") || return 1
  if ! ln -s -- "$candidate" "$choice/bot-active" || ! mv -Tf -- "$choice/bot-active" "$runtime/bot-active"; then
    rm -rf -- "$choice"
    return 1
  fi
  rmdir -- "$choice"
  if [[ ! -e "$runtime/bot" && ! -L "$runtime/bot" ]]; then
    ln -s -- "$candidate" "$runtime/bot"
  fi
  printf 'Linux bot training runtime selected %s.\n' "$backend"
}

if [[ "$mode" != detector ]]; then
  requested=${HKV_TORCH_BACKEND:-auto}
  backend=$requested
  if [[ "$requested" == auto ]]; then
    backend=cpu
    if timeout 8s python3 -B "$scripts/probe-bot-runtime.py" --cuda-driver; then backend=cu126; fi
  elif [[ ! "$backend" =~ ^[a-z0-9]+([.][a-z0-9]+)*$ ]]; then
    echo "Invalid HKV_TORCH_BACKEND: $backend" >&2
    exit 64
  elif [[ "$backend" == cu[0-9]* ]] && ! timeout 8s python3 -B "$scripts/probe-bot-runtime.py" --cuda-driver; then
    echo "No usable CUDA driver for $backend. The current training runtime is still available." >&2
    exit 1
  fi
  if ! install_bot "$backend"; then
    if [[ "$requested" != auto || "$backend" == cpu ]]; then exit 1; fi
    echo "CUDA setup failed. Checking the CPU runtime." >&2
    install_bot cpu
  fi
fi
if [[ "$mode" != bot ]]; then
  setup_trainer "$runtime/detector" cpu 'torch==2.7.0' 'torchvision==0.22.0' -r "$detector_requirements"
  "$runtime/detector/bin/python" -B -c 'import onnx, torch, torchvision; print("Linux detector training runtime ready")'
fi
printf 'Trainer environments are in %s\n' "$runtime"
