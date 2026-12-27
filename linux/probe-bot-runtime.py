#!/usr/bin/env python3
"""Report the Linux bot trainer's available compute without loading a game or model."""

import argparse
import ctypes
import json
import sys


def cuda_driver_available():
    try:
        driver = ctypes.CDLL("libcuda.so.1")
        count = ctypes.c_int()
        return driver.cuInit(0) == 0 and driver.cuDeviceGetCount(ctypes.byref(count)) == 0 and count.value > 0
    except (OSError, AttributeError):
        return False


def training_runtime(backend=None):
    import gymnasium
    import stable_baselines3
    import torch

    cuda, rocm = torch.version.cuda, torch.version.hip
    xpu = getattr(torch.version, "xpu", None)
    build = f"cu{cuda.replace('.', '')}" if cuda else f"rocm{rocm}" if rocm else "xpu" if xpu else "cpu"
    if backend is not None:
        if torch.__version__.partition("+")[0] != "2.8.0":
            raise ValueError(f"Expected PyTorch 2.8.0, got {torch.__version__}.")
        if backend != build and not (rocm and build.startswith(backend + ".")):
            raise ValueError(f"Expected the {backend} PyTorch build, got {build}.")

    def multiply(device):
        values = torch.ones((16, 16), device=device)
        if (values @ values).sum().item() != 4096:
            raise RuntimeError(f"The PyTorch {device} matrix check returned an incorrect result.")

    multiply("cpu")
    report = {"torch": torch.__version__, "gymnasium": gymnasium.__version__, "stable_baselines3": stable_baselines3.__version__,
              "cudaBuild": cuda, "rocmBuild": rocm, "device": "cpu"}
    if build != "cpu":
        device = "xpu" if xpu else "cuda"
        try:
            runtime = getattr(torch, device)
            if not runtime.is_available():
                raise RuntimeError(f"No usable {device.upper()} device in this environment.")
            multiply(device)
            if device == "cuda":
                report.update(device=device, accelerator=runtime.get_device_name())
            else:
                report["acceleratorIssue"] = "XPU passed the device check. This bot trainer uses CPU on XPU builds."
        except (AttributeError, RuntimeError) as error:
            if backend is not None:
                raise ValueError(f"The {backend} runtime failed its device check. {error}") from error
            report["acceleratorIssue"] = str(error)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    options = parser.add_mutually_exclusive_group()
    options.add_argument("--cuda-driver", action="store_true", help="Check the system CUDA driver without importing PyTorch")
    options.add_argument("--backend", help="Require the specified PyTorch build and qualify its device")
    args = parser.parse_args()
    if args.cuda_driver:
        return 0 if cuda_driver_available() else 1
    try:
        print(json.dumps(training_runtime(args.backend)))
    except (ImportError, RuntimeError, ValueError) as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
