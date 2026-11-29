"""Exercise the installed-script launcher selection without downloading torch in CI."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]


@unittest.skipUnless(sys.platform == "win32", "Windows training scripts")
class BotTrainerSetupTests(unittest.TestCase):
    def test_select_after_success_and_preserve_last_working_runtime_on_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            runtime = root / "HollowKnightVision/bot-v1/runtime"
            cpu = runtime / ".bot-venv/Scripts/python.exe"
            gpu = runtime / ".bot-venv-cu126/Scripts/python.exe"
            for exe in (cpu, gpu):
                subprocess.run([sys.executable, "-m", "venv", "--without-pip", exe.parents[1]], check=True)
            # Each venv is real. Stand in for the wheel, hardware and trainer probe.
            (root / "sitecustomize.py").write_text(
                "import os, sys\n"
                "args=sys.orig_argv[1:]\n"
                "if 'pip' in args or any('train_hacker_gym.py' in a for a in args): os._exit(0)\n"
                "if any('get_device_name' in a for a in args): os._exit(int(os.environ['TEST_CUDA_FAILURE']))\n"
            )
            env = dict(os.environ, LOCALAPPDATA=str(root), PYTHONPATH=str(root),
                       PIP_NO_INDEX="1", TEST_CUDA_FAILURE="0")
            setup = ["powershell.exe", "-NoProfile", "-File", str(ROOT / "setup-bot-trainer-windows.ps1"),
                     "-Python", sys.executable, "-TorchBuild"]

            def selected():
                command = ". (Join-Path $env:HKV_TEST_TOOLS 'training-environment-windows.ps1'); Get-HkvBotPython"
                result = subprocess.run(["powershell.exe", "-NoProfile", "-Command", command], check=True,
                                        capture_output=True, text=True, env=dict(env, HKV_TEST_TOOLS=str(ROOT)))
                return Path(result.stdout.strip())

            self.assertEqual(selected(), cpu)
            subprocess.run([*setup, "cu126"], env=env, check=True)
            self.assertEqual(selected(), gpu)
            subprocess.run([*setup, "cpu"], env=env, check=True)
            env["TEST_CUDA_FAILURE"] = "1"
            self.assertNotEqual(subprocess.run([*setup, "cu126"], env=env, capture_output=True).returncode, 0)
            self.assertEqual(selected(), cpu)
            self.assertTrue(gpu.exists() and cpu.exists())


if __name__ == "__main__":
    unittest.main()
