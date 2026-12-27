"""Continue a verified bot from its archived expert dataset in a separate Vision library."""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import pickle
import shutil
from tempfile import TemporaryDirectory
from uuid import uuid4
from zipfile import BadZipFile

import numpy as np

from bot_policy_continuation import gym_observations, save_gym_observations
from bot_training_device import add_device_argument
from evaluate_bot_checkpoints import evaluate_checkpoints, expert_dataset_candidates, load_checkpoint, session_set
from export_bot_policy import export_policy, load_policy_tensors, verify_actor_tensors, write_parity_fixture
from hkv_bot_dataset import ACTION_SIZES, FEATURE_COUNT, HISTORY_LENGTH, SCHEMA_VERSION
from train_behavior_cloning import train
from train_hacker_gym import verified_checkpoint_exit_path


def write_json(path, data):
    path.write_text(json.dumps(data, indent=2, allow_nan=False) + "\n", encoding="utf-8")


def copy_verified_dataset(candidates, digest, target):
    for path in candidates:
        with path.open("rb") as source:
            if hashlib.file_digest(source, "sha256").hexdigest() != digest:
                continue
            source.seek(0)
            with target.open("xb") as output:
                shutil.copyfileobj(source, output)
        with target.open("rb") as dataset:
            if hashlib.file_digest(dataset, "sha256").hexdigest() != digest:
                raise ValueError("The expert dataset changed during the copy")
        return path
    raise ValueError("The checkpoint's exact expert dataset is missing. Import its training bundle or choose its dataset.npz.")


def copy_checkpoint_exit_path(source_run, target_run, library, dataset_sha256):
    evidence = source_run / "exit-path-evidence" / "portable.json"
    if not (source_run / "exit-path-inputs").exists() and not evidence.exists():
        return None
    frozen = verified_checkpoint_exit_path(source_run, dataset_sha256)
    if frozen is None:
        raise ValueError("The expert dataset has frozen exit geometry without its objective receipt")
    labels, connections, receipt = frozen
    inputs = target_run / "exit-path-inputs"
    inputs.mkdir()
    for source, filename, digest in ((labels, "world-ground-lines-v2.json", receipt["labelsSHA256"]),
                                     (connections, "atlas-path-connections-v1.json", receipt["connectionsSHA256"])):
        data = source.read_bytes()
        if hashlib.sha256(data).hexdigest() != digest:
            raise ValueError("A frozen exit path input changed during continuation")
        (inputs / source.name).write_bytes(data)
        (library / filename).write_bytes(data)
    destination = target_run / "exit-path-evidence"
    destination.mkdir()
    write_json(destination / evidence.name, receipt)
    return receipt["objective"]


def archived_parent_loader(checkpoint, manifest, actor, seed):
    from stable_baselines3 import PPO
    from bot_projected_ppo import ColumnExtractor

    weights = load_policy_tensors(checkpoint / "model.zip", manifest["modelSHA256"])
    verify_actor_tensors(actor, weights)

    critic = [value.shape[0] for key, value in weights.items()
              if key.startswith("mlp_extractor.value_net.") and key.endswith(".weight") and value.ndim == 2]
    if len(critic) > 4 or any(not 1 <= units <= 512 for units in critic):
        raise ValueError("Unsupported parent value network")
    kwargs = {"net_arch": {"pi": [layer[0].shape[0] for layer in actor.layers[:-1]], "vf": critic}}
    if isinstance(actor.columns, list):
        kwargs.update(features_extractor_class=ColumnExtractor, features_extractor_kwargs={"columns": actor.columns})

    def load_parent(_, environment, device):
        model = PPO("MlpPolicy", environment, policy_kwargs=kwargs, device=device, seed=seed,
                    learning_rate=3e-4, n_steps=128, batch_size=64)
        model.policy.load_state_dict(weights)
        return model, manifest

    return load_parent


def continue_archive(support, checkpoint, output, vision, *, dataset=None, epochs=20, seed=42, device=None):
    import subprocess

    if epochs <= 0 or seed < 0:
        raise ValueError("Use a positive epoch count and a nonnegative seed")
    checkpoint, support, output = checkpoint.resolve(), support.resolve(), output.absolute()
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new experiment directory")
    entry = load_checkpoint(checkpoint)
    prior, actor, held, _ = entry
    if prior["schemaVersion"] != SCHEMA_VERSION:
        raise ValueError("This checkpoint needs demonstrations re-encoded for the current observation schema")
    if not held or held != session_set(prior, "validationSessions"):
        raise ValueError("The saved validation split overlaps training history or is missing")
    loader = archived_parent_loader(checkpoint, prior, actor, seed)
    domain = prior["botDomain"]
    identifier = str(uuid4())
    candidates = [dataset] if dataset is not None else expert_dataset_candidates(support, [checkpoint], [entry])
    output.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(prefix=".continuation-", dir=output.parent) as work:
        library = Path(work) / "library"
        run = library / "bot-v1" / "training-runs" / identifier
        candidate = library / "bot-v1" / "models" / domain / f"bot-{identifier}"
        run.mkdir(parents=True)
        frozen = run / "dataset.npz"
        original = copy_verified_dataset(candidates, prior["datasetSHA256"], frozen)
        exit_objective = copy_checkpoint_exit_path(original.parent, run, library, prior["datasetSHA256"])
        with np.load(frozen, allow_pickle=False) as archive:
            sessions = archive["session_ids"]
            if sessions.ndim != 1 or sessions.dtype.kind != "U":
                raise ValueError("Invalid expert dataset session identifiers")
            original_ids = set(sessions)
            normalized_ids = {value.upper(): value for value in original_ids}
            if len(normalized_ids) != len(original_ids) or not held < normalized_ids.keys():
                raise ValueError("The dataset does not contain the full held-out split and separate training sessions")
            validation = [normalized_ids[value] for value in sorted(held)]
            validation_rows = np.isin(sessions, validation)
            held_observations = archive["observations"][validation_rows]
        write_json(frozen.with_suffix(".json"), {
            "schemaVersion": SCHEMA_VERSION, "featureCount": FEATURE_COUNT,
            "historyLength": HISTORY_LENGTH, "actionSizes": ACTION_SIZES,
            "datasetSHA256": prior["datasetSHA256"], "examples": len(sessions),
            "skipped": [], "source": "verified-archived-dataset",
        })
        gym_states = gym_observations(support / "bot-v1", domain, checkpoint, prior, include_local_runs=False)
        gym_routes = gym_observations(support / "bot-v1", domain, checkpoint, prior, routes=True, include_local_runs=False)
        manifest = train(frozen, candidate, epochs=epochs, seed=seed, validation_session_ids=validation,
                         parent=checkpoint, parent_loader=loader, gym_states=gym_states, gym_routes=gym_routes,
                         name=f"Offline continuation · {prior['name']}", device=device)
        manifest["botDomain"] = domain
        manifest["ancestorSessions"] = sorted(
            session_set(prior, "trainingSessions") | session_set(prior, "ancestorSessions", []))
        save_gym_observations(candidate, manifest, gym_states)
        save_gym_observations(candidate, manifest, gym_routes, routes=True)
        write_json(candidate / "manifest.json", manifest)
        _, trained = export_policy(candidate)
        fixture = run / "native-parity.json"
        write_parity_fixture(trained, fixture, observations=held_observations)
        subprocess.run([vision, "--hacker-gym-observations", "verify", candidate, fixture], check=True, timeout=45)

        receipt = {
            "schemaVersion": 1, "id": identifier, "createdAt": datetime.now(timezone.utc).isoformat(),
            "botDomain": domain, "modelDirectory": candidate.name, "name": manifest["name"],
            "nativeParity": True, "reusedParentValidation": True, "liveGameplayEvaluated": False,
            "eligibleForActivation": False, "reason": "Offline continuation reuses the parent's validation sessions.",
            "datasetSHA256": manifest["datasetSHA256"], "parentPolicy": manifest["parentPolicy"],
            "trainingSessions": manifest["trainingSessions"], "validationSessions": manifest["validationSessions"],
            "trainingExamples": manifest["trainingExamples"], "validationExamples": manifest["validationExamples"],
            "trainingDevice": manifest["trainingDevice"],
        }
        if exit_objective is not None:
            receipt["exitPathObjective"] = exit_objective
        write_json(candidate / "training-result.json", receipt)
        report = evaluate_checkpoints(frozen, [checkpoint, candidate])
        baseline, continued = report["checkpoints"]
        receipt.update(candidate=continued["recordedActionHistory"], baseline=baseline["recordedActionHistory"],
                       candidateSequential=continued["ownActionHistory"], baselineSequential=baseline["ownActionHistory"])
        write_json(candidate / "training-result.json", receipt)
        write_json(library / "comparison.json", report)
        if output.exists() or output.is_symlink():
            raise ValueError("The requested experiment directory already exists")
        library.rename(output)
    return {"support": str(output), "checkpoint": str(output / candidate.relative_to(library)),
            "comparison": str(output / "comparison.json")}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--support", required=True, type=Path, help="Library containing the imported checkpoint and dataset")
    parser.add_argument("--checkpoint", required=True, type=Path)
    parser.add_argument("--dataset", type=Path, help="Exact original dataset.npz, if stored outside the library")
    parser.add_argument("--output", required=True, type=Path, help="New isolated Vision library")
    parser.add_argument("--vision", required=True, type=Path, help="Vision host used for native policy parity")
    parser.add_argument("--epochs", type=int, default=20)
    parser.add_argument("--seed", type=int, default=42)
    add_device_argument(parser)
    args = parser.parse_args()
    try:
        result = continue_archive(args.support, args.checkpoint, args.output, args.vision, dataset=args.dataset,
                                  epochs=args.epochs, seed=args.seed, device=args.device)
    except (OSError, ValueError, KeyError, TypeError, RuntimeError, BadZipFile, pickle.UnpicklingError) as error:
        parser.exit(1, f"{parser.prog}: {error}\n")
    print(json.dumps(result))


if __name__ == "__main__":
    main()
