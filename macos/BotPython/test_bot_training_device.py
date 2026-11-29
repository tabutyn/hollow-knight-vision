import copy
import importlib.util
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from bot_training_device import training_device


@unittest.skipUnless(importlib.util.find_spec("stable_baselines3"), "requires the bot training runtime")
class TrainingDeviceTests(unittest.TestCase):
    def test_fallbacks_and_cpu_override(self):
        with patch("torch.cuda.is_available", return_value=False), patch("torch.backends.mps.is_available", return_value=False):
            with patch.dict(os.environ, {"HKV_BOT_TRAINING_DEVICE": "cuda"}):
                fallback = training_device(None, None, batch_size=64, rollout=True)
                self.assertEqual((fallback["requested"], fallback["effective"]), ("cuda", "cpu"))
                self.assertIn("unavailable", fallback["reason"])
                self.assertEqual(training_device("cpu", None, batch_size=64, rollout=True)["reason"], "explicit CPU")
            with self.assertRaises(ValueError):
                training_device("unknown", None, batch_size=64, rollout=False)
        with patch("torch.cuda.is_available", return_value=True):
            for timings, expected in [([1, .75], "cuda"), ([1, .99], "cpu"), ([1, RuntimeError("kernel unavailable")], "cpu")]:
                with self.subTest(expected=expected), patch("bot_training_device._benchmark", side_effect=timings):
                    result = training_device("auto", None, batch_size=64, rollout=True)
                    self.assertEqual(result["effective"], expected)
                    if isinstance(timings[1], RuntimeError):
                        self.assertIn("kernel unavailable", result["reason"])

            with patch("bot_training_device._benchmark", return_value=2.0) as benchmark:
                result = training_device("cuda", None, batch_size=64, rollout=True)
                self.assertEqual(result["effective"], "cuda")
                self.assertEqual(benchmark.call_count, 1)

    def test_qualification_rejects_changed_actions_and_nonfinite_critic(self):
        import gymnasium as gym
        import torch
        from stable_baselines3 import PPO
        from bot_training_device import _benchmark

        with gym.make("CartPole-v1") as env:
            policy = PPO("MlpPolicy", env, device="cpu", seed=1, n_steps=8, batch_size=8).policy
        self.assertGreater(_benchmark(policy, "cpu", 8, False), 0)
        with torch.no_grad():
            policy.action_net.weight.zero_()
            policy.action_net.bias.copy_(torch.tensor([1., 0.]))
            other = copy.deepcopy(policy)
            other.action_net.bias.copy_(torch.tensor([0., 1.]))
        with patch("bot_training_device.copy.deepcopy", return_value=other):
            with self.assertRaisesRegex(RuntimeError, "greedy actions differed"):
                _benchmark(policy, "cpu", 8, True)
        with torch.no_grad():
            policy.value_net.weight.fill_(float("nan"))
        with self.assertRaisesRegex(RuntimeError, "non-finite policy update"):
            _benchmark(policy, "cpu", 8, True)

    def test_qualification_preserves_actor_and_rng_and_ppo_reloads_on_cpu(self):
        import gymnasium as gym
        import numpy as np
        import torch
        from stable_baselines3 import PPO
        from bot_training_device import _benchmark
        from gym_general_training import EncounterExplorationPolicy
        from hkv_bot_dataset import ACTION_SIZES, FEATURE_COUNT, HISTORY_LENGTH, FEATURE_NAMES

        class Practice(gym.Env):
            observation_space = gym.spaces.Box(-4, 4, (FEATURE_COUNT * HISTORY_LENGTH,), np.float32)
            action_space = gym.spaces.MultiDiscrete(ACTION_SIZES)

            def reset(self, *, seed=None, options=None):
                super().reset(seed=seed)
                return self.observation_space.low.copy(), {}

            def step(self, action):
                return self.observation_space.high.copy(), float(action[0] == 1), False, False, {}

        env = Practice()
        torch.set_num_threads(1)
        source = PPO("MlpPolicy", env, device="cpu", seed=7, n_steps=8, batch_size=8, n_epochs=1)
        initial = {k: v.clone() for k, v in source.policy.state_dict().items()}
        rng = torch.get_rng_state().clone()
        device = os.environ.get("HKV_TEST_BOT_DEVICE", "cpu")
        self.assertGreater(_benchmark(source.policy, "cpu", 8, True), 0)
        receipt = training_device(device, source.policy, batch_size=8, rollout=True)
        self.assertEqual(receipt["effective"], device, receipt)
        self.assertTrue(torch.equal(rng, torch.get_rng_state()))
        for key, value in initial.items():
            self.assertTrue(torch.equal(value, source.policy.state_dict()[key]))
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "model.zip"
            source.save(path)
            learner = PPO.load(path, device=receipt["effective"], env=env,
                               custom_objects={"policy_class": EncounterExplorationPolicy})
            learner.policy.observation_schema = FEATURE_NAMES
            learner.policy.attack_temperature = learner.policy.blocked_recovery_temperature = 1.5
            learner.learn(8)
            self.assertFalse(torch.equal(learner.policy.action_net.weight.cpu(), source.policy.action_net.weight))
            learner.save(path)
            restored = PPO.load(path, device="cpu")
            obs, _ = env.reset()
            np.testing.assert_array_equal(learner.predict(obs, deterministic=True)[0],
                                          restored.predict(obs, deterministic=True)[0])
