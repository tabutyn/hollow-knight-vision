#!/usr/bin/env bash
set -euo pipefail

scripts=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"

# Simulate only the installer and driver probes. Exercise the real publication
# paths, fallback, and interpreter resolution without downloading wheels.
cat > "$work/bin/python3" <<'SH'
#!/usr/bin/env bash
[[ "${TEST_CUDA_DRIVER:-}" == yes && "$*" == *--cuda-driver ]]
SH
cat > "$work/bin/uv" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" == venv ]]; then
  environment="${@: -1}"
  mkdir -p "$environment/bin"
  cat > "$environment/bin/python" <<'PY'
#!/usr/bin/env bash
set -euo pipefail
requested="${@: -1}"
installed=$(cat "$(dirname "$0")/build")
[[ "$requested" == "$installed" && "$requested" != "${TEST_FAIL_BACKEND:-}" ]]
PY
  chmod +x "$environment/bin/python"
elif [[ "$2" == install ]]; then
  printf '%s\n' "$6" > "$(dirname "$4")/build"
elif [[ "$2" != check ]]; then
  exit 1
fi
SH
chmod +x "$work/bin/uv" "$work/bin/python3"
export PATH="$work/bin:$PATH" UV="$work/bin/uv"
export HKV_TRAINING_ENV="$work/runtime"

HKV_TORCH_BACKEND=cpu bash "$scripts/setup-training.sh" bot
cpu=$(bash "$scripts/setup-training.sh" --bot-python)
[[ "$cpu" == "$HKV_TRAINING_ENV"/bot-runtimes/cpu.*/bin/python && -x "$HKV_TRAINING_ENV/bot/bin/python" ]]

if TEST_CUDA_DRIVER=yes TEST_FAIL_BACKEND=cu126 HKV_TORCH_BACKEND=cu126 bash "$scripts/setup-training.sh" bot; then
  echo 'A failed CUDA qualification was accepted.' >&2
  exit 1
fi
[[ "$(bash "$scripts/setup-training.sh" --bot-python)" == "$cpu" ]]
if compgen -G "$HKV_TRAINING_ENV/bot-runtimes/cu126.*" >/dev/null; then
  echo 'An incomplete CUDA runtime survived installation.' >&2
  exit 1
fi

TEST_CUDA_DRIVER=yes TEST_FAIL_BACKEND=cu126 HKV_TORCH_BACKEND=auto bash "$scripts/setup-training.sh" bot
[[ "$(bash "$scripts/setup-training.sh" --bot-python)" == "$cpu" ]]

TEST_CUDA_DRIVER=yes HKV_TORCH_BACKEND=auto bash "$scripts/setup-training.sh" bot
accelerated=$(bash "$scripts/setup-training.sh" --bot-python)
[[ "$accelerated" == "$HKV_TRAINING_ENV"/bot-runtimes/cu126.*/bin/python && -x "$cpu" ]]
printf 'Verified CPU and CUDA selection, automatic fallback, and retained runtime after failed qualification.\n'
