"""A Knight-centered 18 x 32 view built solely from the compact features."""

import torch
from torch import nn
from stable_baselines3 import PPO
from stable_baselines3.common.torch_layers import BaseFeaturesExtractor


class SpatialFeatures(BaseFeaturesExtractor):
    def __init__(self, observation_space):
        if observation_space.shape != (229,):
            raise ValueError("Expected the compact Traverse projection")
        super().__init__(observation_space, features_dim=133 + 32 * 3 * 4)
        self.register_buffer("cols", torch.arange(32) - 16, persistent=False)
        self.register_buffer("rows", 8 - torch.arange(18), persistent=False)
        self.conv = nn.Sequential(
            nn.Conv2d(5, 16, 3, padding=1), nn.ReLU(),
            nn.Conv2d(16, 32, 3, padding=1, stride=2), nn.ReLU(),
            nn.AdaptiveMaxPool2d((3, 4)), nn.Flatten())

    def raster(self, x):
        # Both axes use screen width as the unit, y positive up. The encoder
        # supplies axis-aligned line segments and center-relative enemy boxes.
        marks = x[:, 133:].reshape(-1, 16, 6)
        enemies = x[:, 113:128].reshape(-1, 3, 5)
        center, radius = enemies[..., :2], enemies[..., 2:4] / 2
        a = torch.cat((marks[..., :2], center - radius), 1)
        b = torch.cat((marks[..., 2:4], center + radius), 1)
        low = (torch.minimum(a, b) * 32).floor()
        high = (torch.maximum(a, b) * 32).floor()
        col = (self.cols >= low[..., :1]) & (self.cols <= high[..., :1])
        row = (self.rows >= low[..., 1:]) & (self.rows <= high[..., 1:])
        # Rectangles wholly outside the crop stay absent, even at a border.
        coverage = row.unsqueeze(-1) & col.unsqueeze(-2)
        valid = torch.cat((marks[..., 5], enemies[..., 4]), 1) > 0.5
        coverage = coverage & valid[:, :, None, None]
        # 0 spikes, .33 ground, .66 wall, 1 door. Channel 4 is enemies.
        kind = (marks[..., 4] * 3).round().long().clamp(0, 3)
        kind = torch.cat((kind, torch.full_like(kind[:, :3], 4)), 1)
        image = x.new_zeros((x.size(0), 5, 18, 32))
        image.scatter_add_(1, kind[:, :, None, None].expand_as(coverage), coverage.to(x.dtype))
        return image.clamp_max_(1)

    def forward(self, x):
        # Preserve exact movement, enemies, route guidance and geometry counts
        # in the direct branch. Route directions are not world coordinates.
        return torch.cat((x[:, :133], self.conv(self.raster(x))), dim=1)


def model_options():
    return PPO, {"policy_kwargs": dict(
        features_extractor_class=SpatialFeatures, share_features_extractor=False,
        net_arch=dict(pi=[96, 96], vf=[96, 96]))}
