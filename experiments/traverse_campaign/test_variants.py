"""Offline tests. No game process, validated map or deployed weights required."""

import copy
import os
from pathlib import Path
import sys
import unittest

import gymnasium as gym
import numpy as np
import torch
from stable_baselines3 import PPO
from stable_baselines3.common.buffers import RolloutBuffer
from stable_baselines3.common.logger import Logger

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fit_simba import fit, freeze
from variants import auxiliary, set_attention, spatial_cnn, temporal_cnn

if (Path(__file__).parent / "variants" / "simba.py").exists():
    from variants import simba
else:
    from variants import simba_template as simba


torch.set_num_threads(1)
HEADS = (3, 3, 2, 2, 2, 2, 2, 2, 2)


class Space(gym.Env):
    observation_space = gym.spaces.Box(-4, 4, (229,), dtype=np.float32)
    action_space = gym.spaces.MultiDiscrete(HEADS)


def construct(module=None):
    if module is None:
        trainer, options = PPO, dict(policy_kwargs=dict(net_arch=dict(pi=[160, 160], vf=[160, 160])))
    else:
        trainer, options = module.model_options()
    m = trainer("MlpPolicy", Space(), seed=521309, device="cpu", n_steps=1792, n_epochs=3,
                batch_size=256, ent_coef=0.01, target_kl=0.015, learning_rate=3.5e-5, **options)
    m.set_logger(Logger(None, []))
    m._current_progress_remaining = 1.
    return m


def actor(m):
    p = m.policy
    return torch.nn.Sequential(p.pi_features_extractor, p.mlp_extractor.policy_net, p.action_net)


def observations():
    # A previous Windows rollout is optional. Only use it to test the input
    # contract. Fresh actions are always sampled from the subject model.
    sample = os.getenv("TRAVERSE_OFFLINE_SAMPLE")
    if sample:
        from policy import encode
        with np.load(sample, allow_pickle=False) as z:
            projected = encode(z["obs"], "compact_control")
        if projected.shape[1] != 229 or len(projected) < 512:
            raise ValueError("Bad offline sample")
        return torch.tensor(projected[:512], dtype=torch.float32)
    rng = np.random.default_rng(182)
    x = rng.uniform(-0.4, 0.4, (512, 229)).astype(np.float32)
    x[:, 106] = ((5 - np.arange(len(x)) // 37 % 5) / 16)
    x[:, 117:128:5] = 1
    x[:, 137::6] = rng.choice([0, .33, .66, 1], (512, 16))
    x[:, 138::6] = rng.integers(2, size=(512, 16))
    return torch.from_numpy(x)


@torch.no_grad()
def make_buffer(model, x):
    b = RolloutBuffer(256, Space.observation_space, Space.action_space, n_envs=2, device="cpu")
    torch.manual_seed(420)
    a, v, lp = model.policy(x)
    b.observations[:] = x.numpy().reshape(2, 256, 229).transpose(1, 0, 2)
    b.actions[:] = a.numpy().reshape(2, 256, 9).transpose(1, 0, 2)
    b.values[:] = v.numpy().reshape(2, 256).T
    b.log_probs[:] = lp.numpy().reshape(2, 256).T
    b.episode_starts[::100] = 1
    b.rewards[:] = np.random.default_rng(3).normal(0, 0.05, (256, 2))
    b.full = True
    b.compute_returns_and_advantage(torch.zeros(2), np.ones(2))
    return b


def update(model, buffer):
    np.random.seed(9304)
    torch.manual_seed(9304)
    model.rollout_buffer = buffer
    model.train()
    model.policy.set_training_mode(False)


class Structure(unittest.TestCase):
    def test_motion_axes_and_current_skip(self):
        features = temporal_cnn.TemporalFeatures(Space.observation_space)
        with torch.no_grad():
            features.pairs.weight.zero_()
            features.pairs.weight[0, 5] = torch.tensor([1., -1.])
        x = torch.zeros(1, 229)
        x[0, 5:128:32] = torch.tensor([0., 1., 3., 2.])
        x[0, 141] = 1.
        y = features(x)
        torch.testing.assert_close(y[0, :96:32], torch.tensor([-1., -2., 1.]).tanh())
        torch.testing.assert_close(y[:, 96:], x[:, 96:])

    def test_set_order_padding_and_empty_backprop(self):
        net = set_attention.TerrainSet(Space.observation_space)
        x = observations()[:3].clone()
        x[0, 138::6] = 0
        x[1, 138::6] = 1
        x[2, 138::6] = torch.arange(16) % 2
        permuted = x.clone()
        slots = permuted[:, 133:].reshape(3, 16, 6)
        slots[..., :5].masked_fill_(slots[..., 5:6] == 0, 2.)
        slots.copy_(slots.flip(1))
        out = net(x)
        torch.testing.assert_close(out, net(permuted))
        self.assertEqual(out[0, 133:].abs().sum().item(), 0)
        out.square().mean().backward()
        self.assertTrue(all(p.grad.isfinite().all() for p in net.parameters()))
        self.assertGreater(net.query.weight.grad.abs().sum().item(), 0)

    def test_spatial_kinds_reversal_overlap_edges_and_empty(self):
        net = spatial_cnn.SpatialFeatures(Space.observation_space)
        x = torch.zeros(3, 229)
        slots = x[0, 133:].reshape(16, 6)
        slots[:6] = torch.tensor([
            [-.25, -.125, .25, -.125, .33, 1], [.25, -.125, -.25, -.125, .33, 1],
            [-.125, -.125, -.125, .125, .66, 1], [.25, .125, .5, .125, 0, 1],
            [.75, .25, 1., .25, 1., 1], [0., 0., .4, 0., 1., 0]])
        x[0, 113:118] = torch.tensor([0., 0., .0625, .0625, 1.])
        x[1, 133:139] = torch.tensor([0., 0., 0., .0625, 1., 1.])
        image = net.raster(x)
        self.assertEqual(image.shape, (3, 5, 18, 32))
        self.assertEqual(image[0].sum((1, 2)).tolist(), [8, 17, 9, 0, 9])
        self.assertEqual(image[0, 1, 12, 8:25].sum(), 17)
        self.assertEqual(image[0, 2, 4:13, 12].sum(), 9)
        self.assertEqual(image[1, 3, 6:9, 16].sum(), 3)
        self.assertEqual(image[2].sum(), 0)

    def test_normalization_fit_is_frozen_and_checkpointed(self):
        data = np.zeros((10, 229))
        data[:, 1] = np.arange(10)
        stats, n = fit([data[:4], data[4:]], lambda x, _: x)
        self.assertEqual(n, 10)
        self.assertAlmostEqual(stats["mean"][1], 4.5)
        self.assertAlmostEqual(stats["scale"][1], np.std(data[:, 1]))
        self.assertEqual(stats["scale"][0], .01)
        frozen = freeze("FROZEN = None", stats)
        with self.assertRaises(ValueError):
            freeze(frozen, stats)
        net = simba.SimbaFeatures(Space.observation_space, **stats)
        before = net.mean.clone()
        net.train()
        net(torch.ones(2, 229)).sum().backward()
        self.assertTrue(torch.equal(before, net.state_dict()["mean"]))

    def test_auxiliary_labels_never_cross_reset_or_tail(self):
        x = np.zeros((16, 2, 229), np.float32)
        x[:, :, 106] = 5 / 16
        x[3:, 0, 106] = 4 / 16
        x[8:, 1, 106] = 1 / 16
        starts = np.zeros((16, 2))
        starts[0] = 1
        starts[8, 1] = 1
        labels, valid = auxiliary.damage_targets(x, starts)
        self.assertEqual(np.where(labels[:, 0, 0])[0].tolist(), [1, 2])
        self.assertEqual(np.where(labels[:, 0, 1])[0].tolist(), [0, 1, 2])
        self.assertEqual(labels[:, 1].sum(), 0)
        self.assertEqual(valid[:, 1, 1].sum(), 0)
        self.assertFalse(valid[6:8, 1, 0].any())
        self.assertTrue(valid[8:14, 1, 0].all())
        self.assertFalse(valid[-2:].any())
        x[1, 0, 106] = 0
        self.assertFalse(auxiliary.damage_targets(x, starts)[1][0, 0].any())


class Integration(unittest.TestCase):
    def test_zero_auxiliary_weight_matches_stock_ppo(self):
        base, aux = construct(), construct(auxiliary)
        aux.coefficient = 0.
        batch = make_buffer(base, observations())
        update(base, copy.deepcopy(batch))
        update(aux, batch)
        for name, value in base.policy.state_dict().items():
            torch.testing.assert_close(value, aux.policy.state_dict()[name], atol=1e-7, rtol=1e-6)
        self.assertEqual(base._n_updates, aux._n_updates)

    def test_actor_replay_ppo_and_resume(self):
        x = observations()
        if simba.FROZEN is None:
            self.addCleanup(setattr, simba, "FROZEN", None)
            simba.FROZEN = fit([x.numpy()], lambda data, _: data)[0]
        for mod in [temporal_cnn, set_attention, simba, spatial_cnn, auxiliary]:
            with self.subTest(module=mod.__name__):
                model = construct(mod)
                net = actor(model)
                trainable = sum(p.numel() for p in net.parameters())
                self.assertTrue(60000 < trainable < 70000, trainable)
                model.policy.set_training_mode(False)
                with torch.no_grad():
                    before = net(x[:32])
                    self.assertEqual(before.shape, (32, 20))
                    logits = torch.cat([net(row[None]) for row in x[:32]])
                    torch.testing.assert_close(before, logits, atol=2e-5, rtol=1e-6)
                    batch = make_buffer(model, x)
                    actions = torch.tensor(batch.actions[:32, 0]).long()
                    issued = sum(dist.log_softmax(-1).gather(1, actions[:, i:i+1])
                                 for i, dist in enumerate(logits.split(HEADS, 1)))
                    np.testing.assert_allclose(issued.numpy().ravel(), batch.log_probs[:32, 0],
                                               atol=2e-5, rtol=1e-6)
                    original = copy.deepcopy(model.policy.state_dict())
                update(model, batch)
                self.assertTrue(torch.isfinite(net(x[:32])).all())
                self.assertFalse(torch.equal(before, net(x[:32])))
                if mod is auxiliary:
                    self.assertFalse(torch.equal(original["damage_heads.weight"],
                                                 model.policy.damage_heads.weight))
                restored = construct(mod)
                restored.policy.load_state_dict(model.policy.state_dict())
                restored.policy.optimizer.load_state_dict(copy.deepcopy(model.policy.optimizer.state_dict()))
                restored._n_updates = model._n_updates
                new = make_buffer(model, x)
                update(model, copy.deepcopy(new))
                update(restored, new)
                for name, v in model.policy.state_dict().items():
                    torch.testing.assert_close(v, restored.policy.state_dict()[name], rtol=0, atol=0)
                print(f"{mod.__name__} actor={trainable} steps={model._n_updates}", flush=True)


if __name__ == "__main__":
    unittest.main(verbosity=2)
