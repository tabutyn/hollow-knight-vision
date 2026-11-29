"""Qualify the compute device for a bot policy without changing its weights."""
import copy
import json
import os
import statistics
import time


DEVICES = ("auto", "cpu", "cuda", "mps")


def add_device_argument(parser):
    parser.add_argument("--device", choices=DEVICES,
                        help="Training device (default: HKV_BOT_TRAINING_DEVICE, or auto). "
                             "Auto compares warmed CPU and accelerator policy work on this host.")


def _benchmark(policy, device, batch_size, rollout, n_envs=1, n_epochs=3):
    import torch

    # Optimizer steps and random action samples belong only to this disposable copy.
    probe = copy.deepcopy(policy).to(device)
    optimizer = torch.optim.Adam(probe.parameters(), lr=0.00004)
    width, = policy.observation_space.shape
    inputs = torch.linspace(-0.5, 0.5, steps=batch_size * width).reshape(batch_size, width)
    with torch.no_grad():
        expected = policy.get_distribution(inputs).mode()
        x = inputs.to(device)
        if not torch.equal(probe.get_distribution(x).mode().cpu(), expected):
            raise RuntimeError("accelerator greedy actions differed from the CPU reference")
    actions = expected.to(device)

    def measure():
        started = time.perf_counter()
        if rollout:
            # Match how many environment steps feed one gradient update.
            with torch.no_grad():
                for _ in range(max(1, round(batch_size / (n_envs * n_epochs)))):
                    probe(inputs[:n_envs].to(device))[0].cpu()
        x = inputs.to(device)
        if rollout:
            value, log_prob, entropy = probe.evaluate_actions(x, actions)
            loss = value.square().mean() - log_prob.mean() - 0.012 * entropy.mean()
        else:
            loss = -probe.get_distribution(x).log_prob(actions).mean()
        optimizer.zero_grad()
        loss.backward()
        norm = torch.nn.utils.clip_grad_norm_(probe.parameters(), 0.5)
        optimizer.step()
        # Fetching these scalars also waits for queued device work.
        if not (loss.isfinite() & norm.isfinite() & next(probe.parameters()).isfinite().all()).item():
            raise RuntimeError("non-finite policy update")
        return (time.perf_counter() - started) * 1000

    with torch.random.fork_rng(devices=[] if device == "cpu" else [0],
                               device_type=device if device != "cpu" else "cuda"):
        measure()
        return statistics.median(measure() for _ in range(3))


def training_device(requested, policy, *, batch_size, rollout, n_envs=1, n_epochs=3):
    import torch

    requested = requested if requested is not None else os.environ.get("HKV_BOT_TRAINING_DEVICE", "auto")
    if requested not in DEVICES:
        raise ValueError(f"Unknown bot training device {requested!r}. Choose from {', '.join(DEVICES)}.")
    receipt = dict(requested=requested, effective="cpu", workload="ppo" if rollout else "demonstrations")
    if requested == "cpu":
        receipt["reason"] = "explicit CPU"
    else:
        available = {"cuda": torch.cuda.is_available(), "mps": torch.backends.mps.is_available()}
        candidate = next((d for d in available if available[d]), None) if requested == "auto" else requested
        if not available.get(candidate):
            receipt["reason"] = f"{candidate or 'accelerator'} unavailable in this PyTorch runtime"
        else:
            timings = {}
            receipt["milliseconds"] = timings
            if requested == "auto":
                timings["cpu"] = _benchmark(policy, "cpu", batch_size, rollout, n_envs, n_epochs)
            try:
                timings[candidate] = _benchmark(policy, candidate, batch_size, rollout, n_envs, n_epochs)
            except (RuntimeError, NotImplementedError) as error:
                receipt["reason"] = f"{candidate} qualification failed: {error}"
            else:
                # Keep CPU when the apparent gain is within ordinary timing noise.
                if requested != "auto" or timings[candidate] <= timings["cpu"] * 0.9:
                    receipt.update(effective=candidate, reason="qualified accelerator")
                else:
                    receipt["reason"] = "accelerator did not improve warmed time by 10%"
    print(json.dumps({"trainingDevice": receipt}), flush=True)
    return receipt
