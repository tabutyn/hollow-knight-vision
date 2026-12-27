import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from uuid import uuid4

import numpy as np

from evaluate_bot_checkpoints import evaluate_checkpoints
from hkv_bot_dataset import ACTION_SIZES, FEATURE_NAMES, HISTORY_LENGTH, SCHEMA_VERSION


class CheckpointEvaluationTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.dataset = self.root / 'dataset.npz'
        width = len(FEATURE_NAMES) * HISTORY_LENGTH
        # The projected actor responds to the previous horizontal input.
        self.column = width - len(FEATURE_NAMES) + 9
        observations = np.zeros((5, width), dtype=np.float32)
        observations[1, self.column] = 1
        actions = np.array([[1, 0, 0, 1], [2, 0, 0, 1], [1, 0, 0, 1], [1, 0, 0, 1], [0, 0, 0, 0]])
        np.savez(self.dataset, observations=observations, actions=actions,
                 continued_attacks=np.array([False, True, False, False, False]),
                 session_ids=['shared', 'shared', 'extra', 'earlier', 'training'], segments=np.zeros(5, dtype=int))
        self.digest = hashlib.sha256(self.dataset.read_bytes()).hexdigest()

    def checkpoint(self, name, held, *, domain='gameplay', ancestors=(), outputs=None):
        directory = self.root / name
        directory.mkdir()
        model = b'opaque checkpoint ' + name.encode()
        (directory / 'model.zip').write_bytes(model)
        model_hash = hashlib.sha256(model).hexdigest()
        contract = dict(featureNames=FEATURE_NAMES, historyLength=HISTORY_LENGTH, actionSizes=ACTION_SIZES)
        manifest = dict(contract, schemaVersion=SCHEMA_VERSION, name=name, botDomain=domain,
                        modelSHA256=model_hash, datasetSHA256=self.digest, validationSessions=held,
                        trainingSessions=['training'], ancestorSessions=list(ancestors))
        (directory / 'manifest.json').write_text(json.dumps(manifest))
        (directory / 'training-result.json').write_text(json.dumps(dict(nativeParity=True, botDomain=domain, modelDirectory=name)))
        weights = [0, 0, 4, 0, 0, 0, 0, 0, 0, -4]
        biases = [0, 2, 0, 0, 0, 0, 0, 0, 0, 2] if outputs is None else outputs
        policy = dict(contract, schemaVersion=2, observationSchemaVersion=SCHEMA_VERSION, inputColumns=[self.column],
                      sourceCheckpointSHA256=model_hash,
                      layers=[dict(inputSize=1, outputSize=10, activation='linear', weights=weights, biases=biases)])
        data = json.dumps(policy).encode()
        (directory / 'runtime-policy.json').write_bytes(data)
        (directory / 'runtime-manifest.json').write_text(json.dumps(dict(schemaVersion=1, policyFile='runtime-policy.json',
            policySHA256=hashlib.sha256(data).hexdigest(), sourceCheckpointSHA256=model_hash)))
        return directory

    def test_shared_metrics_and_held_attack_release(self):
        first = self.checkpoint('baseline', ['SHARED', 'EXTRA', 'EARLIER'])
        second = self.checkpoint('candidate', ['shared', 'earlier'], ancestors=['EARLIER'], outputs=[0] * 10)
        report = evaluate_checkpoints(self.dataset, [first, second])
        self.assertEqual(report['validationSessions'], ['SHARED'])
        self.assertEqual(report['validationExamples'], 2)
        baseline, candidate = report['checkpoints']
        self.assertEqual(baseline['recordedActionHistory']['exactActionAccuracy'], 1)
        self.assertEqual(baseline['ownActionHistory']['exactActionAccuracy'], 0.5)
        self.assertEqual(baseline['recordedActionHistory']['heads'][3]['support'], [1, 1])
        self.assertGreater(candidate['recordedActionHistory']['negativeLogLikelihood'], baseline['recordedActionHistory']['negativeLogLikelihood'])

    def test_rejects_checkpoint_without_unseen_shared_sessions(self):
        first = self.checkpoint('one', ['shared'])
        second = self.checkpoint('two', ['SHARED', 'training'], ancestors=['shared'])
        with self.assertRaisesRegex(ValueError, 'No shared validation sessions'):
            evaluate_checkpoints(self.dataset, [first, second])

    def test_rejects_cross_domain_and_replaced_dataset(self):
        first = self.checkpoint('one', ['shared'])
        second = self.checkpoint('two', ['shared'], domain='hacker')
        with self.assertRaisesRegex(ValueError, 'same domain and exact expert dataset'):
            evaluate_checkpoints(self.dataset, [first, second])
        with self.dataset.open('ab') as stream:
            stream.write(b'changed')
        with self.assertRaisesRegex(ValueError, 'expert dataset does not match'):
            evaluate_checkpoints(self.dataset, [first])

    def test_rejects_changed_policy(self):
        first = self.checkpoint('one', ['shared'])
        (first / 'runtime-policy.json').write_text('{}')
        with self.assertRaisesRegex(ValueError, 'failed verification'):
            evaluate_checkpoints(self.dataset, [first])

    def test_locates_gym_origin_dataset_in_the_library(self):
        original = str(uuid4())
        selected = self.checkpoint('bot-' + str(uuid4()), ['shared'])
        manifest_file = selected / 'manifest.json'
        manifest = json.loads(manifest_file.read_bytes())
        manifest['gymEvidence'] = {'base': 'bot-' + original}
        manifest_file.write_text(json.dumps(manifest))
        training = self.root / 'bot-v1' / 'training-runs' / original
        training.mkdir(parents=True)
        (training / 'dataset.npz').write_bytes(self.dataset.read_bytes())

        report = evaluate_checkpoints(None, [selected], support=self.root)
        self.assertEqual(report, evaluate_checkpoints(self.dataset, [selected]))

    def test_finds_matching_copy_and_ignores_a_different_dataset(self):
        selected = self.checkpoint('bot-' + str(uuid4()), ['shared'])
        runs = self.root / 'bot-v1' / 'training-runs'
        unrelated = runs / selected.name.removeprefix('bot-')
        unrelated.mkdir(parents=True)
        (unrelated / 'dataset.npz').write_bytes(b'Different dataset')
        with self.assertRaisesRegex(ValueError, 'matching expert dataset is missing'):
            evaluate_checkpoints(None, [selected], support=self.root)

        matching = runs / str(uuid4())
        matching.mkdir()
        (matching / 'dataset.npz').write_bytes(self.dataset.read_bytes())
        self.assertEqual(evaluate_checkpoints(None, [selected], support=self.root)['validationSessions'], ['SHARED'])


if __name__ == '__main__':
    unittest.main()
