"""Permutation-invariant, motion-conditioned attention over typed line segments."""

import torch
from torch import nn
from stable_baselines3 import PPO
from stable_baselines3.common.torch_layers import BaseFeaturesExtractor


class TerrainSet(BaseFeaturesExtractor):
    def __init__(self, observation_space):
        if observation_space.shape != (229,):
            raise ValueError("Expected the compact Traverse projection")
        super().__init__(observation_space, features_dim=261)
        self.segment = nn.Sequential(nn.Linear(6, 32), nn.Tanh(), nn.Linear(32, 64), nn.Tanh())
        self.query = nn.Linear(128, 64)

    def forward(self, x):
        slots = x[:, 133:].reshape(-1, 16, 6)
        valid = slots[..., 5:6] > 0.5
        features = self.segment(slots.masked_fill(~valid, 0)).masked_fill(~valid, 0)
        mean = features.sum(1) / valid.sum(1).clamp_min(1)
        # Motion includes the current and recent path directions. A finite
        # sentinel makes an empty row safe even during backpropagation.
        query = self.query(x[:, :128]).unsqueeze(-1)
        logits = torch.bmm(features, query) * (64 ** -0.5)
        scores = logits.masked_fill(~valid, torch.finfo(logits.dtype).min)
        weights = scores.softmax(dim=1).masked_fill(~valid, 0)
        attended = (weights * features).sum(1)
        # Retain counts and overflow separately from the visible subset.
        return torch.cat((x[:, :133], mean, attended), dim=1)


def model_options():
    return PPO, {"policy_kwargs": dict(
        features_extractor_class=TerrainSet, share_features_extractor=False,
        net_arch=dict(pi=[128, 144], vf=[128, 144]))}
