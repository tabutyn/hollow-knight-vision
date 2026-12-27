"""Run with the installed bot Python and the package's training/BotPython on PYTHONPATH."""
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from types import SimpleNamespace

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from gym_workers import trusted_payload, checked_game, collect, main, sha256, utc_time, wait_for_observations, worker_game


class LinuxWorkers(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.game = self.root / "modded" / "hollow_knight.x86_64"
        data = self.game.parent / "hollow_knight_Data"
        managed = data / "Managed"
        self.receiver = managed / "Mods/HollowKnightVisionInputReceiver/HollowKnightVisionInputReceiver.dll"
        self.receiver.parent.mkdir(parents=True)
        for file in (self.game, self.game.parent / "UnityPlayer.so", managed / "Assembly-CSharp.dll",
                     managed / "libunityscenerepacker.so", managed / "MMHOOK_Assembly-CSharp.dll", self.receiver):
            file.write_bytes(b"fixture")
        self.game.chmod(0o700)
        (data / "globalgamemanagers").write_bytes(b"Hollow Knight\x001.5.12620\x006000.0.61f1\x00")

    def test_checkpoint_requires_independent_pin_and_unchanged_bytes(self):
        model = self.root / "model.zip"
        model.write_bytes(b"fixture")
        pin = sha256(model)
        self.assertEqual(trusted_payload(model, pin, pin), b"fixture")
        with self.assertRaises(ValueError):
            trusted_payload(model, pin, "0" * 64)
        model.write_bytes(b"replacement")
        with self.assertRaises(ValueError):
            trusted_payload(model, pin, pin)

    def test_missing_game_or_receiver_never_launches_another_install(self):
        with patch("gym_workers.HackerGym") as launch, patch("gym_workers.verify") as verify:
            for path in (self.root / "missing", self.game):
                self.receiver.unlink(missing_ok=True)
                argv = ["hnv-training", "--root", str(self.root), "--vision", "host",
                        "collect", "--steam-game", str(path)]
                with patch.object(sys, "argv", argv), self.assertRaises((ValueError, FileNotFoundError)):
                    main()
            verify.assert_not_called()
            launch.assert_not_called()

    def test_standalone_requires_matching_nonsteam_receipt(self):
        receipt = self.game.parent / "hkv-game-install.json"
        with self.assertRaises(FileNotFoundError):
            checked_game(self.game, True)
        for steam, digest in ((True, sha256(self.receiver)), (False, "different")):
            receipt.write_text(json.dumps(dict(installed=True, steamLibrarySource=steam, receiverSHA256=digest)))
            with self.assertRaises(ValueError):
                checked_game(self.game, True)
        receipt.write_text(json.dumps(dict(installed=True, steamLibrarySource=False, receiverSHA256=sha256(self.receiver))))
        self.assertEqual(checked_game(self.game, True)[0], self.game)

    def test_each_player_has_private_unity_lock_and_shared_assets(self):
        (self.game.parent / "unity.lock").write_text("original")
        for i in range(2):
            player = worker_game(self.game, self.root / str(i))
            self.assertFalse((player.parent / "unity.lock").exists())
            (player.parent / "unity.lock").write_text(str(i))
            self.assertEqual(checked_game(player, False)[1], sha256(self.receiver))
            self.assertFalse(player.samefile(self.game))
        self.assertEqual((self.root / "0/unity.lock").read_text(), "0")
        self.assertEqual((self.game.parent / "unity.lock").read_text(), "original")

    def test_utc_and_receiver_wait_budget(self):
        self.assertEqual(utc_time("2026-12-21T13:34:26Z"), utc_time("2026-12-21T10:04:26-03:30"))
        rows = [{"readyAt": 101}, {"readyAt": 100}]
        with patch("gym_workers.time.time", return_value=105), patch("gym_workers.time.sleep") as sleep:
            wait_for_observations(115, rows)
            sleep.assert_called_once_with(10)
            sleep.reset_mock()
            wait_for_observations(150, rows)
            sleep.assert_called_once_with(13)
            sleep.reset_mock()
            wait_for_observations(104, rows)
            sleep.assert_not_called()

    def test_two_paced_workers_and_private_cleanup(self):
        closed = []

        class Worker:
            def __init__(self, game, **kwargs):
                slot = int(game.parent.name)
                self.directory = game.parent
                self.episode = str(slot)
                self.worker = SimpleNamespace(pid=100 + slot)
                self.encoder = SimpleNamespace(pid=200 + slot)
                self.path_reachable = self.usable = True
                self.mirrored = bool(slot)
                self.last_frame = dict(episode=self.episode, ticks=0, gameState="PLAYING", heroAvailable=True,
                                       sceneName="Tutorial_01", grounded=True, heroX=34, heroY=11, health=5,
                                       noSave=True, invincible=False, simulationHz=60)

            def reset(self, **kwargs):
                return np.ones(828, dtype=np.float32), {}

            def step(self, action):
                self.last_frame["ticks"] += 6
                physical = action.tolist()
                if self.mirrored:
                    physical[0] = 3 - physical[0]
                return np.ones(828, dtype=np.float32), 0.0, False, False, {"applied": physical, "reason": ""}

            def close(self):
                closed.append(self.episode)

        args = SimpleNamespace(root=self.root, workers=2, steps=3, interval=0.02, observe_at=None,
                               vision="vision", labels="labels", connections="graph", target={},
                               policy={}, standalone_game=False)
        actor = lambda obs, rng: ([1] + [0] * 8, -1.0)
        with patch("gym_workers.HackerGym", Worker), patch("gym_workers.actor_function", return_value=actor):
            result, batches = collect(args, self.game, self.root)
        self.assertCountEqual(closed, ["0", "1"])
        self.assertFalse(list(self.root.glob("players-*")))
        self.assertEqual(result["observations"], 6)
        self.assertGreater(result["overlapSeconds"], 0)
        for slot, row in enumerate(batches):
            self.assertEqual(row["physical"][:, 0].tolist(), [slot + 1] * 3)
            self.assertEqual(row["ticks"].tolist(), [6, 12, 18])
            self.assertGreaterEqual(row["end"][-1] - row["start"][0], 0.03)


if __name__ == "__main__":
    unittest.main()
