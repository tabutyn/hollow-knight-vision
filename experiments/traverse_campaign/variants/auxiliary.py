"""PPO with two training-only predictions of a future observed health drop.

Only the standard compact actor is used for behavior cloning and play. The
extra heads are checkpointed with the policy and trained in the same PPO step.
"""

import numpy as np
import torch
from torch import nn
from torch.nn import functional as F
from stable_baselines3 import PPO
from stable_baselines3.common.utils import explained_variance


HORIZONS = (2, 8)
HEALTH = 3 * 32 + 10


def damage_targets(observations, starts):
    """Label complete windows in [decision, worker] order, before shuffling.

    A missing next observation (reset, death, timeout, rollout end) censors
    the entire horizon. No terminal event is guessed from a reset's health.
    """
    if (observations.ndim != 3 or observations.shape[2] != 229
            or starts.shape != observations.shape[:2]):
        raise ValueError("Expected an unflattened compact rollout")
    health = observations[:, :, HEALTH]
    if not np.isfinite(health).all() or not np.isin(starts, (0, 1)).all():
        raise ValueError("Invalid health or episode boundaries")
    labels = np.zeros((*starts.shape, len(HORIZONS)), np.float32)
    valid = np.zeros_like(labels)
    for i, horizon in enumerate(HORIZONS):
        if len(health) <= horizon:
            continue
        n = len(health) - horizon
        ok = health[:n] > 0
        drop = np.zeros_like(ok)
        for k in range(1, horizon + 1):
            following = health[k:k + n]
            ok &= (starts[k:k + n] == 0) & (following > 0)
            drop |= following < health[k - 1:k - 1 + n]
        labels[:n, :, i] = drop & ok
        valid[:n, :, i] = ok
    return labels, valid


class AuxiliaryPPO(PPO):
    coefficient = 0.1

    def _setup_model(self):
        super()._setup_model()
        policy = self.policy
        if self.observation_space.shape != (229,) or policy.action_net.in_features != 160:
            raise ValueError("This experiment requires the compact 160 x 160 policy")
        policy.damage_heads = nn.Linear(160, len(HORIZONS)).to(self.device)
        policy.optimizer.add_param_group({"params": policy.damage_heads.parameters()})

    def train(self):
        # Specialize the clipped PPO objective to the campaign's categorical
        # multi-action policy. Compare coefficient=0 against stock PPO in tests.
        b, p = self.rollout_buffer, self.policy
        if (not b.full or b.generator_ready or self.clip_range_vf is not None
                or self.use_sde or not self.normalize_advantage):
            raise ValueError("Expected a fresh campaign PPO buffer and settings")
        labels, valid = damage_targets(b.observations, b.episode_starts)
        for i, horizon in enumerate(HORIZONS):
            self.logger.record(f"train/eligible_{horizon}", int(valid[..., i].sum()))
            self.logger.record(f"train/drops_{horizon}", int(labels[..., i].sum()))
        # Flatten every array in SB3's environment-first order. Future targets
        # are separate tensors and cannot enter the actor or critic inputs.
        def flat(a):
            return torch.as_tensor(b.swap_and_flatten(a), device=self.device)

        x, actions = flat(b.observations), flat(b.actions).float()
        old, returns, adv = (flat(a).flatten() for a in (b.log_probs, b.returns, b.advantages))
        y, mask = flat(labels), flat(valid)
        p.set_training_mode(True)
        self._update_learning_rate(p.optimizer)
        clip = self.clip_range(self._current_progress_remaining)
        metrics = []
        stopped = False
        for _ in range(self.n_epochs):
            order = np.random.permutation(len(x))
            epoch_kl = []
            for start in range(0, len(order), self.batch_size):
                idx = order[start:start + self.batch_size]
                batch = x[idx]
                values, lp, entropy = p.evaluate_actions(batch, actions[idx])
                a = adv[idx]
                if len(a) > 1:
                    a = (a - a.mean()) / (a.std() + 1e-8)
                log_ratio = lp - old[idx]
                ratio = log_ratio.exp()
                with torch.no_grad():
                    kl = ((ratio - 1) - log_ratio).mean().item()
                    epoch_kl.append(kl)
                    if self.target_kl is not None and kl > 1.5 * self.target_kl:
                        stopped = True
                        break
                pg = -torch.minimum(a * ratio, a * ratio.clamp(1 - clip, 1 + clip)).mean()
                value = F.mse_loss(returns[idx], values.flatten())
                ent = -entropy.mean()
                hidden = p.mlp_extractor.forward_actor(p.pi_features_extractor(batch))
                logits = p.damage_heads(hidden)
                aux = F.binary_cross_entropy_with_logits(logits, y[idx], reduction="none")
                aux = (aux * mask[idx]).sum() / mask[idx].sum().clamp_min(1)
                loss = pg + self.ent_coef * ent + self.vf_coef * value + self.coefficient * aux
                p.optimizer.zero_grad()
                loss.backward()
                nn.utils.clip_grad_norm_(p.parameters(), self.max_grad_norm, error_if_nonfinite=True)
                p.optimizer.step()
                clipped = ((ratio - 1).abs() > clip).float().mean()
                metrics.append([v.detach().item() for v in (pg, value, ent, aux, clipped, loss)])
            self._n_updates += 1
            if stopped:
                break
        if not metrics:
            raise RuntimeError("PPO stopped without a usable minibatch")
        names = ("policy_gradient_loss", "value_loss", "entropy_loss", "damage_loss",
                 "clip_fraction", "loss")
        for name, mean in zip(names, np.mean(metrics, axis=0)):
            self.logger.record("train/" + name, float(mean))
        self.logger.record("train/approx_kl", float(np.mean(epoch_kl)))
        self.logger.record("train/clip_range", clip)
        self.logger.record("train/n_updates", self._n_updates)
        self.logger.record("train/explained_variance",
                           explained_variance(b.values.flatten(), b.returns.flatten()))


def model_options():
    return AuxiliaryPPO, {"policy_kwargs": dict(net_arch=dict(pi=[160, 160], vf=[160, 160]))}
