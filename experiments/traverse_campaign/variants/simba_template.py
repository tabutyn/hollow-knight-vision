"""Small SimBa-style actor and critic. Fit the training constants before admission."""

import torch
from torch import nn
from stable_baselines3 import PPO
from stable_baselines3.common.torch_layers import BaseFeaturesExtractor


# The private, pinned version embeds the fitted statistics here. The public
# template deliberately cannot start an experiment with identity statistics.
FROZEN = None


class Residual(nn.Module):
    def __init__(self, width):
        super().__init__()
        self.delta = nn.Sequential(
            nn.LayerNorm(width), nn.Linear(width, width * 4), nn.ReLU(),
            nn.Linear(width * 4, width))

    def forward(self, x):
        return x + self.delta(x)


class SimbaFeatures(BaseFeaturesExtractor):
    def __init__(self, observation_space, mean, scale):
        if observation_space.shape != (229,):
            raise ValueError("Expected the compact Traverse projection")
        super().__init__(observation_space, features_dim=56)
        self.register_buffer("mean", torch.tensor(mean, dtype=torch.float32))
        self.register_buffer("scale", torch.tensor(scale, dtype=torch.float32))
        if (self.mean.shape != (229,) or self.scale.shape != (229,) or
                not self.mean.isfinite().all() or not self.scale.isfinite().all() or
                not (self.scale > 0).all()):
            raise ValueError("Invalid train-only statistics")
        self.features = nn.Sequential(nn.Linear(229, 56), Residual(56), Residual(56),
                                      nn.LayerNorm(56))

    def forward(self, x):
        return self.features(((x - self.mean) / self.scale).clamp(-10, 10))


def model_options():
    if FROZEN is None:
        raise ValueError("First fit the normalization on the training recordings")
    return PPO, {"policy_kwargs": dict(
        features_extractor_class=SimbaFeatures, share_features_extractor=False,
        features_extractor_kwargs=FROZEN, net_arch=dict(pi=[], vf=[]))}
