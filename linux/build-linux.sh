#!/usr/bin/env bash
set -euo pipefail

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
project="$root/windows/src/HollowKnightVision.Windows.Host/HollowKnightVision.Windows.Host.csproj"
desktop="$root/linux/src/HollowKnightVision.Desktop/HollowKnightVision.Desktop.csproj"
case "$(uname -m)" in
  x86_64) runtime=linux-x64 ;;
  aarch64) runtime=linux-arm64 ;;
  *) echo "Unsupported Linux architecture: $(uname -m)" >&2; exit 69 ;;
esac

if (( $# > 1 )); then
  echo "Usage: build-linux.sh [PACKAGE_DIRECTORY]" >&2
  exit 64
fi
target=${1:-"$root/linux/artifacts/$runtime"}
if [[ -e "$target" ]]; then
  echo "Choose a new package directory: $target already exists." >&2
  exit 73
fi
target=$(realpath -m -- "$target")
mkdir -p -- "$(dirname -- "$target")"
stage=$(mktemp -d -- "$(dirname -- "$target")/.hkv-package.XXXXXX")
trap 'rm -rf -- "$stage"' EXIT

cd "$root"
"${DOTNET:-dotnet}" publish "$project" -c Release -r "$runtime" --self-contained true -o "$stage"
mv -- "$stage/HollowKnightVision.Windows.Host" "$stage/hollow-knight-vision"
"${DOTNET:-dotnet}" publish "$desktop" -c Release -r "$runtime" --self-contained true -o "$stage/desktop"
ln -s -- desktop/HollowKnightVision.Desktop "$stage/hollow-knight-vision-desktop"
mkdir -p "$stage/training"
install -D -m 644 "$root/macos/score-visual-replay.py" "$stage/diagnostics/score-visual-replay.py"
install -m 644 "$root/macos/camera_diagnostics.py" "$stage/diagnostics/"
install -m 644 "$root/macos/analyze-input-paths.py" "$stage/diagnostics/"
cp -r "$root/models" "$stage/"
cp "$root/macos/Sources/HollowKnightVision/Resources/playing-policy-inputs.json" "$stage/training/"
for trainer in BotPython TrainingPython; do
  mkdir -p "$stage/training/$trainer"
  find "$root/macos/$trainer" -maxdepth 1 -type f -name '*.py' ! -name 'test_*' \
    -exec cp -- '{}' "$stage/training/$trainer/" \;
done
cp "$root/macos/BotPython/requirements.txt" "$stage/training/BotPython/"
cp "$root/windows/TrainingPython/requirements-windows.txt" "$stage/training/TrainingPython/requirements-onnx.txt"
install -m 755 "$root/linux/setup-training.sh" "$root/linux/probe-bot-runtime.py" "$stage/training/"
install -m 755 "$root/linux/prepare-modded-game.py" "$stage/training/"
mkdir -p "$stage/training/receiver-source"
cp -- "$root/macos/hollow-knight-input-receiver/src/"{*.cs,*.csproj} "$stage/training/receiver-source/"
install -m 755 "$root/linux/test-readiness.py" "$stage/hollow-knight-vision-readiness"
"$stage/hollow-knight-vision" --model-probe "$stage/models/shared-object-model" >/dev/null
python3 -B "$root/linux/write-runtime-build-info.py" "$root" "$stage" "$runtime"
mv -T -- "$stage" "$target"
printf 'Built %s\n' "$target/hollow-knight-vision" "$target/hollow-knight-vision-desktop" "$target/hollow-knight-vision-readiness"
