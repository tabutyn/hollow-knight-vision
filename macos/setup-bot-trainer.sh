#!/bin/zsh
set -euo pipefail
script_dir=${0:A:h}
support=${HKV_BOT_SUPPORT:-"$HOME/Library/Application Support/HollowKnightVision/bot-v1"}
environment="$support/training-env"
configured=${HKV_BOT_PYTHON:-}
if [[ -n "$configured" && "$configured" != */* ]]; then
  configured=${commands[$configured]:-}
fi
run=false
if [[ ${1:-} == --run ]]; then
  shift
  (( $# )) || { print -u2 "Expected a Python command after --run."; exit 64; }
  run=true
elif (( $# )); then
  print -u2 "Usage: setup-bot-trainer.sh [--run PYTHON_ARGUMENTS...]"
  exit 64
fi

if $run; then
  if [[ -x "$configured" ]]; then
    exec "$configured" "$@"
  fi
  # Development installations can already have a complete trainer outside the bundle.
  typeset -a candidates
  candidates=("$environment/bin/python")
  if [[ -r "$script_dir/bot-training-environment.txt" ]]; then
    candidates+=("$(<"$script_dir/bot-training-environment.txt")")
  fi
  candidates+=("$script_dir/.bot-venv/bin/python")
  for candidate in "${candidates[@]}"; do
    if [[ "$candidate" == "$environment/bin/python" && -e "${environment}.installing" ]]; then continue; fi
    if [[ -x "$candidate" ]] && "$candidate" -B -c 'import stable_baselines3' >/dev/null 2>&1; then
      exec "$candidate" "$@"
    fi
  done
elif [[ -f "$script_dir/Package.swift" ]]; then
  # Preserve the checkout setup command used by existing development scripts.
  environment="$script_dir/.bot-venv"
fi

mkdir -p "${environment:h}"
# Both bot domains can request their first setup simultaneously. The OS releases
# this lock on exit, including after an interrupted installation.
lock_file="${environment}.lock"
: >> "$lock_file"
zmodload zsh/system
zsystem flock -e -f setup_fd "$lock_file"
python="$environment/bin/python"
if ! $run || [[ -e "${environment}.installing" || ! -x "$python" ]] || ! "$python" -B -c 'import stable_baselines3' >/dev/null 2>&1; then
  : > "${environment}.installing"
  if [[ ! -x "$python" ]]; then
    base=$configured
    if [[ -z "$base" ]]; then
      # Finder launches often omit the Homebrew and python.org bin directories.
      for version in 3.13 3.12 3.11 3.10; do
        for candidate in "${commands[python$version]:-}" "/opt/homebrew/bin/python$version" "/usr/local/bin/python$version" \
            "/Library/Frameworks/Python.framework/Versions/$version/bin/python$version"; do
          if [[ -x "$candidate" ]]; then base=$candidate; break 2; fi
        done
      done
    fi
    if [[ ! -x "$base" ]]; then
      print -u2 "Install Python 3.10–3.13 to set up the bot trainer."
      exit 69
    fi
    "$base" -m venv "$environment"
  fi
  print "Setting up the bot training environment in $environment"
  "$python" -m pip install -r "$script_dir/BotPython/requirements.txt"
  "$python" -m pip check
  "$python" -B -c 'import stable_baselines3'
  "$python" -m pip freeze > "$environment/installed-requirements.txt"
  /bin/rm -f -- "${environment}.installing"
fi
zsystem flock -u "$setup_fd"
if $run; then exec "$python" "$@"; fi
print "Bot training environment ready: $python"
