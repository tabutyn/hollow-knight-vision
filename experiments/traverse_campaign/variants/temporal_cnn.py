"""Temporal policy for the fixed 4 x 32 + 101 Traverse observations."""

import torch
from torch import nn
from stable_baselines3 import PPO
from stable_baselines3.common.torch_layers import BaseFeaturesExtractor


class TemporalFeatures(BaseFeaturesExtractor):
    def __init__(self, observation_space):
        if observation_space.shape != (229,):
            raise ValueError("Expected the compact Traverse projection")
        super().__init__(observation_space, features_dim=229)
        self.pairs = nn.Conv1d(32, 32, kernel_size=2)
        nn.init.orthogonal_(self.pairs.weight, gain=2 ** 0.5)
        nn.init.zeros_(self.pairs.bias)

    def forward(self, x):
        frames = x[:, :128].reshape(-1, 4, 32)
        # Each learned filter spans all 32 channels in two consecutive frames.
        # Keep the three positions in chronological order and the current
        # motion frame unfiltered. No padding, future samples or recurrent state.
        pairs = self.pairs(frames.transpose(1, 2)).tanh()
        return torch.cat((pairs.transpose(1, 2).flatten(1), x[:, 96:]), dim=1)


def model_options():
    return PPO, {"policy_kwargs": dict(
        features_extractor_class=TemporalFeatures, share_features_extractor=False,
        net_arch=dict(pi=[160, 160], vf=[160, 160]))}
