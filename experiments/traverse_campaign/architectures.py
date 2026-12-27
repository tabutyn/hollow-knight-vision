"""Compact Traverse policy factories for a paired experiment."""

from pathlib import Path
import sys
from importlib.util import module_from_spec, spec_from_file_location

from stable_baselines3 import PPO
from stable_baselines3.common.logger import Logger

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "traverse_2x2"))
from common import STEPS
from policy import Space

DENSE = {
    "control": [160, 160],
    "wide": [296, 296],
    "funnel": [176, 128],
    "expansion": [120, 272],
}
OTHER = ("temporal_cnn", "set_attention", "simba", "spatial_cnn", "auxiliary")


def variant_source(name):
    if name not in OTHER:
        raise ValueError(f"Unknown architecture {name}")
    return Path(__file__).parent / "variants" / f"{name}.py"


def make_model(cell, seed):
    name = cell.removeprefix("compact_")
    trainer = PPO
    if name in DENSE:
        layers = DENSE[name]
        options = {"policy_kwargs": {"net_arch": {"pi": layers, "vf": layers}}}
    else:
        path = variant_source(name)
        if not path.is_file():
            raise ValueError(f"Missing {name} source. Prepare its local training configuration first.")
        spec = spec_from_file_location(f"traverse_variant_{name}", path)
        module = module_from_spec(spec)
        spec.loader.exec_module(module)
        trainer, options = module.model_options()
        if not issubclass(trainer, PPO) or options.keys() - {"policy_kwargs"}:
            raise ValueError(f"Invalid model options for {name}")
    model = trainer(
        "MlpPolicy", Space(229), **options, learning_rate=3.5e-5,
        ent_coef=0.01, target_kl=0.015, n_steps=STEPS, batch_size=256,
        n_epochs=3, device="cpu", seed=seed,
    )
    model.set_logger(Logger(None, []))
    model._current_progress_remaining = 1.0
    return model
