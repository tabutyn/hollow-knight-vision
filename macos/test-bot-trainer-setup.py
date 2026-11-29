"""Exercise first-use setup offline using an isolated, minimal trainer wheel."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import zipfile


class InstalledBotTrainerTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        self.resources = root / "Installed Vision.app/Contents/Resources"
        (self.resources / "BotPython").mkdir(parents=True)
        self.script = self.resources / "setup-bot-trainer.sh"
        source = Path(__file__).resolve().parent
        shutil.copy2(source / self.script.name, self.script)
        shutil.copy2(source / "BotPython/requirements.txt", self.resources / "BotPython")
        self.support = root / "Bot Support"
        wheels = root / "wheels"
        wheels.mkdir()
        self.wheel = wheels / "stable_baselines3-2.9.2-py3-none-any.whl"
        self.env = dict(os.environ, HKV_BOT_SUPPORT=str(self.support), PIP_NO_INDEX="1",
                        PIP_FIND_LINKS=str(wheels), PIP_DISABLE_PIP_VERSION_CHECK="1", PIP_NO_CACHE_DIR="1")
        self.env.pop("HKV_BOT_PYTHON", None)
        self.args = [str(self.script), "--run", "-c",
                     "import stable_baselines3,sys; print(stable_baselines3.marker, sys.argv[1])", "argument with spaces"]

    def add_wheel(self):
        info = "stable_baselines3-2.9.2.dist-info/"
        files = {"stable_baselines3/__init__.py": "marker = 'isolated trainer'",
                 info + "METADATA": "Metadata-Version: 2.1\nName: stable-baselines3\nVersion: 2.9.2\n",
                 info + "WHEEL": "Wheel-Version: 1.0\nRoot-Is-Purelib: true\nTag: py3-none-any\n"}
        files[info + "RECORD"] = "\n".join(name + ",," for name in [*files, info + "RECORD"])
        with zipfile.ZipFile(self.wheel, "w") as archive:
            for path, contents in files.items():
                archive.writestr(path, contents)

    def test_two_first_runs_share_one_setup_and_recover_a_failed_install(self):
        failed = subprocess.run(self.args, env=self.env, capture_output=True, timeout=120)
        self.assertNotEqual(failed.returncode, 0)
        self.assertTrue((self.support / "training-env.installing").exists(), failed.stderr)
        self.add_wheel()
        launches = [subprocess.Popen(self.args, env=self.env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                     text=True) for _ in range(2)]
        logs = []
        for launch in launches:
            log, _ = launch.communicate(timeout=120)
            logs.append(log)
            self.assertEqual(launch.returncode, 0, log)
            self.assertIn("isolated trainer argument with spaces", log)
        self.assertEqual(sum(log.count("Setting up the bot training environment") for log in logs), 1)
        self.assertFalse((self.support / "training-env.installing").exists())
        self.assertIn("stable", (self.support / "training-env/installed-requirements.txt").read_text())
        self.assertFalse((self.resources / ".bot-venv").exists())

    def test_installed_build_reuses_its_recorded_checkout_environment(self):
        self.add_wheel()
        # A marked search path exercises the real import probe without using a workstation trainer.
        env = dict(self.env, PYTHONPATH=str(self.wheel))
        (self.resources / "bot-training-environment.txt").write_text(sys.executable + "\n")
        result = subprocess.run(self.args, env=env, check=True, capture_output=True, text=True, timeout=20)
        self.assertIn("isolated trainer argument with spaces", result.stdout)
        self.assertFalse(self.support.exists())

    def test_explicit_interpreter_skips_install_and_preserves_arguments(self):
        env = dict(self.env, HKV_BOT_PYTHON=sys.executable)
        result = subprocess.run([str(self.script), "--run", "-c", "import sys; print(sys.argv[1])", "a b"],
                                env=env, check=True, capture_output=True, text=True)
        self.assertEqual(result.stdout.strip(), "a b")
        self.assertFalse(self.support.exists())


if __name__ == "__main__":
    unittest.main()
