#!/usr/bin/env python3
"""Score verified bot checkpoints on their shared held-out demonstrations."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
from uuid import UUID
from zipfile import BadZipFile

import numpy as np

from bot_action_history import sequential_inputs
from hkv_bot_dataset import ACTION_SIZES, HISTORY_LENGTH, SCHEMAS, demonstration_controls
from train_bot_job import action_metrics


class RuntimeActor:
    """Evaluate the primary actor from its portable weights."""

    def __init__(self, payload, width):
        columns = payload.get('inputColumns')
        if payload['schemaVersion'] == 1 and columns is None:
            self.columns = slice(None)
        elif (payload['schemaVersion'] == 2 and isinstance(columns, list) and columns
              and all(type(column) is int and 0 <= column < width for column in columns)
              and columns == sorted(set(columns))):
            self.columns = columns
            width = len(columns)
        else:
            raise ValueError('Invalid runtime actor input layout')

        layers = payload['layers']
        if not 1 <= len(layers) <= 4:
            raise ValueError('Invalid runtime actor depth')
        self.layers = []
        for index, layer in enumerate(layers):
            output_size = layer['outputSize']
            hidden = index < len(layers) - 1
            if (layer['inputSize'] != width or type(output_size) is not int or not 1 <= output_size <= 512
                    or layer['activation'] != ('tanh' if hidden else 'linear')):
                raise ValueError('Invalid runtime actor layer')
            # Match the native CPU actor's double accumulation and float layer outputs.
            weights = np.asarray(layer['weights'], dtype=np.float32)
            biases = np.asarray(layer['biases'], dtype=np.float32)
            if (weights.shape != (width * output_size,) or biases.shape != (output_size,)
                    or not np.isfinite(weights).all() or not np.isfinite(biases).all()):
                raise ValueError('Invalid runtime actor parameters')
            self.layers.append((weights.reshape(output_size, width).astype(np.float64), biases, hidden))
            width = output_size
        if width != sum(ACTION_SIZES):
            raise ValueError('Invalid runtime actor action space')

    def logits(self, observations):
        current = observations[:, self.columns]
        for weights, biases, hidden in self.layers:
            values = np.einsum('bi,oi->bo', current, weights, dtype=np.float64) + biases
            current = (np.tanh(values) if hidden else values).astype(np.float32)
            if not np.isfinite(current).all():
                raise ValueError('Non-finite runtime actor output')
        return current

    def predict(self, observation, *, deterministic):
        # Adapter for the recorded-state action history evaluator used during training.
        heads = np.split(self.logits(observation[None, :])[0], np.cumsum(ACTION_SIZES)[:-1])
        return np.asarray([head.argmax() for head in heads]), None

    def score(self, observations, actions):
        prediction = np.empty_like(actions)
        total_loss = 0.0
        for start in range(0, len(observations), 512):
            batch = slice(start, start + 512)
            logits = self.logits(observations[batch]).astype(np.float64)
            for index, head in enumerate(np.split(logits, np.cumsum(ACTION_SIZES)[:-1], axis=1)):
                prediction[batch, index] = head.argmax(axis=1)
                head -= head.max(axis=1, keepdims=True)
                chosen = head[np.arange(len(head)), actions[batch, index]]
                total_loss += (np.logaddexp.reduce(head, axis=1) - chosen).sum()
        return action_metrics(actions, prediction, float(total_loss / len(actions)))


def session_set(manifest, field, default=None):
    sessions = manifest.get(field, default)
    if not isinstance(sessions, list) or any(not isinstance(value, str) or not value for value in sessions):
        raise ValueError(f'Invalid {field} in checkpoint manifest')
    return {value.upper() for value in sessions}


def load_checkpoint(directory):
    try:
        manifest = json.loads((directory / 'manifest.json').read_bytes())
        result = json.loads((directory / 'training-result.json').read_bytes())
        domain = manifest['botDomain']
        if (domain not in ('gameplay', 'hacker') or result.get('nativeParity') is not True
                or result.get('botDomain') != domain or result.get('modelDirectory') != directory.name):
            raise ValueError('Choose a verified Gameplay or Hacker checkpoint directory')
        version = manifest['schemaVersion']
        names = SCHEMAS.get(version)
        if (not names or manifest['featureNames'] != names or manifest['historyLength'] != HISTORY_LENGTH
                or manifest['actionSizes'] != ACTION_SIZES):
            raise ValueError('Incompatible checkpoint observation and action contract')

        runtime = json.loads((directory / 'runtime-manifest.json').read_bytes())
        if runtime['schemaVersion'] != 1 or runtime['policyFile'] != 'runtime-policy.json':
            raise ValueError('Incompatible runtime manifest')
        with (directory / 'runtime-policy.json').open('rb') as policy_file:
            weights = policy_file.read(16 * 1024 * 1024 + 1)
        with (directory / 'model.zip').open('rb') as model_file:
            model_hash = hashlib.file_digest(model_file, 'sha256').hexdigest()
        if (len(weights) > 16 * 1024 * 1024 or hashlib.sha256(weights).hexdigest() != runtime['policySHA256']
                or model_hash != runtime['sourceCheckpointSHA256'] or model_hash != manifest['modelSHA256']):
            raise ValueError('Runtime export or checkpoint file failed verification')
        payload = json.loads(weights)
        if (payload['observationSchemaVersion'] != version or payload['featureNames'] != names
                or payload['historyLength'] != HISTORY_LENGTH or payload['actionSizes'] != ACTION_SIZES
                or payload['sourceCheckpointSHA256'] != model_hash):
            raise ValueError('Runtime export disagrees with the checkpoint manifest')
        actor = RuntimeActor(payload, len(names) * HISTORY_LENGTH)
        held = session_set(manifest, 'validationSessions')
        seen = session_set(manifest, 'trainingSessions') | session_set(manifest, 'ancestorSessions', [])
        return manifest, actor, held - seen, runtime['policySHA256']
    except (OSError, KeyError, TypeError, ValueError) as error:
        raise ValueError(f'{directory}: {error}') from error


def expert_dataset_candidates(support, checkpoints, entries):
    runs = support / 'bot-v1' / 'training-runs'
    paths = {}
    for directory, (manifest, _, _, _) in zip(checkpoints, entries):
        evidence = manifest.get('gymEvidence') or {}
        origin = evidence.get('base') if isinstance(evidence, dict) else None
        for name in (origin, directory.name):
            if not isinstance(name, str):
                continue
            try:
                identifier = UUID(name.removeprefix('bot-'))
            except ValueError:
                continue
            candidate = runs / str(identifier) / 'dataset.npz'
            if candidate.is_file():
                paths[candidate] = None
    # A matching dataset can also have been retained by another checkpoint in a shared library.
    for candidate in sorted(runs.glob('*/dataset.npz')):
        if candidate.is_file():
            paths[candidate] = None
    return paths.keys()


def read_expert_dataset(candidates, dataset_hash, *, exact_path):
    for candidate in candidates:
        with candidate.open('rb') as stream:
            if hashlib.file_digest(stream, 'sha256').hexdigest() != dataset_hash:
                continue
            stream.seek(0)
            with np.load(stream, allow_pickle=False) as archive:
                actions, _ = demonstration_controls(archive)
                return archive['observations'], actions, archive['session_ids'], archive['segments']
    if exact_path:
        raise ValueError('The expert dataset does not match the checkpoint manifests')
    raise ValueError('The matching expert dataset is missing from this library. Choose the original dataset.npz or import its training bundle.')


def validate_expert_arrays(observations, actions, sessions, segments, version):
    count = len(actions)
    if (observations.shape != (count, len(SCHEMAS[version]) * HISTORY_LENGTH) or observations.dtype != np.float32
            or actions.shape != (count, len(ACTION_SIZES))
            or sessions.shape != (count,) or sessions.dtype.kind != 'U' or segments.shape != (count,)
            or not np.issubdtype(segments.dtype, np.integer) or not np.issubdtype(actions.dtype, np.integer)
            or not ((actions >= 0) & (actions < np.asarray(ACTION_SIZES))).all()):
        raise ValueError('Invalid expert dataset arrays')


def evaluate_checkpoints(dataset, checkpoints, *, support=None):
    entries = [load_checkpoint(directory) for directory in checkpoints]
    first = entries[0][0]
    version, domain = first['schemaVersion'], first['botDomain']
    dataset_hash = first['datasetSHA256']
    shared = entries[0][2].copy()
    for manifest, _, held, _ in entries:
        if (manifest['botDomain'], manifest['schemaVersion'], manifest['datasetSHA256']) != (domain, version, dataset_hash):
            raise ValueError('Compare checkpoints from the same domain and exact expert dataset')
        shared.intersection_update(held)
    if not shared:
        raise ValueError('No shared validation sessions outside the checkpoints’ training and ancestor sessions')

    candidates = [dataset] if dataset is not None else expert_dataset_candidates(support, checkpoints, entries)
    observations, actions, sessions, segments = read_expert_dataset(candidates, dataset_hash, exact_path=dataset is not None)
    validate_expert_arrays(observations, actions, sessions, segments, version)
    sessions = np.char.upper(sessions)
    if not shared.issubset(set(sessions)):
        raise ValueError('The expert dataset is missing shared validation sessions')
    held = np.isin(sessions, sorted(shared))
    observations, actions, sessions, segments = (values[held] for values in (observations, actions, sessions, segments))
    if not np.isfinite(observations).all() or np.abs(observations).max() > 4:
        raise ValueError('Invalid held-out observation values')

    scores = []
    for directory, (manifest, actor, _, policy_hash) in zip(checkpoints, entries):
        sequential = sequential_inputs(actor, observations, sessions, segments)
        scores.append({'checkpoint': directory.name, 'name': manifest['name'],
                       'modelSHA256': manifest['modelSHA256'], 'runtimePolicySHA256': policy_hash,
                       'recordedActionHistory': actor.score(observations, actions),
                       'ownActionHistory': actor.score(sequential, actions)})
    return {'schemaVersion': 1, 'botDomain': domain, 'observationSchemaVersion': version,
            'evaluation': 'recorded-expert-states', 'datasetSHA256': dataset_hash,
            'validationSessions': sorted(shared), 'validationExamples': len(actions), 'checkpoints': scores}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    data = parser.add_mutually_exclusive_group(required=True)
    data.add_argument('--dataset', type=Path, help='Original dataset.npz from the training run')
    data.add_argument('--support', type=Path, help='Look up the exact original dataset in this Vision library')
    parser.add_argument('checkpoint', type=Path, nargs='+', help='Verified checkpoint directories from the same domain and dataset')
    args = parser.parse_args(argv)
    try:
        report = evaluate_checkpoints(args.dataset, args.checkpoint, support=args.support)
    except (OSError, KeyError, TypeError, ValueError, BadZipFile) as error:
        parser.exit(1, f'{parser.prog}: {error}\n')
    print(json.dumps(report, indent=2, allow_nan=False))


if __name__ == '__main__':
    main()
