"""Produce a new, self-contained private variant from a verified training split."""

import argparse
import hashlib
import json
from pathlib import Path
import sys

import numpy as np




def fit(rows, encode):
    total = np.zeros(229, np.float64)
    squares = np.zeros_like(total)
    count = 0
    for observations in rows:
        x = np.asarray(encode(observations, "compact_control"), dtype=np.float64)
        if x.ndim != 2 or x.shape[1] != 229 or not np.isfinite(x).all():
            raise ValueError("Invalid projected observations")
        total += x.sum(0)
        squares += (x * x).sum(0)
        count += len(x)
    if not count:
        raise ValueError("Empty training split")
    mean = total / count
    scale = np.sqrt(np.maximum(squares / count - mean * mean, 1e-4))
    return dict(mean=mean.tolist(), scale=scale.tolist()), count


def verified_training(folder, manifest_sha256):
    manifest = (folder / "manifest.json").read_bytes()
    if hashlib.sha256(manifest).hexdigest() != manifest_sha256:
        raise ValueError("Unrecognized demonstration manifest")
    split = json.loads(manifest)
    from common import recording_path, validate_splits
    validate_splits(split)
    for row in split["train"]:
        path = recording_path(folder, row)
        with np.load(path, allow_pickle=False) as data:
            x = data["obs"]
            if x.shape != (row["decisions"], 828):
                raise ValueError("Wrong demonstration shape")
            yield x


def freeze(template, stats):
    marker = "FROZEN = None"
    if template.count(marker) != 1:
        raise ValueError("Use the original unpopulated template")
    return template.replace(marker, "FROZEN = " + json.dumps(stats, allow_nan=False))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("recordings", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--manifest-sha256", required=True)
    parser.add_argument("--template", type=Path,
                        default=Path(__file__).parent / "variants/simba_template.py")
    args = parser.parse_args()
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "traverse_2x2"))
    from policy import encode
    stats, count = fit(verified_training(args.recordings, args.manifest_sha256), encode)
    code = freeze(args.template.read_text(encoding="utf-8"), stats)
    with args.destination.open("xb") as output:
        output.write(code.encode("utf-8"))
    print(json.dumps(dict(decisions=count, manifestSHA256=args.manifest_sha256,
                          sourceSHA256=hashlib.sha256(code.encode("utf-8")).hexdigest())))


if __name__ == "__main__":
    main()
