from contextlib import redirect_stdout
from io import StringIO
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
from uuid import uuid4

from hacker_gym import waypoint_contact
import waypoint_practice
from waypoint_practice import pin_sequences


class WaypointReceiptTests(unittest.TestCase):
    target = dict(id="first", radiusPx=5)
    hit = dict(tick=1418, feetXpx=100, feetYpx=60, targetXpx=103, targetYpx=61, distancePx=4)

    def frame(self, contact):
        return dict(ticks=1422, waypointArrival=dict(id="first", contact=contact))

    def test_contact_between_decisions(self):
        self.assertEqual(waypoint_contact(self.frame(self.hit), self.target, 1416), self.hit)
        self.assertIsNone(waypoint_contact(self.frame(None), self.target, 1416))

    def test_wrong_target_old_tick_bad_geometry_and_unsupported_receiver(self):
        for frame in (dict(ticks=1422), dict(ticks=1422, waypointArrival=dict(id="other", contact=self.hit)),
                      self.frame(dict(self.hit, tick=1416)), self.frame(dict(self.hit, tick=1423)),
                      self.frame(dict(self.hit, distancePx=2)), self.frame(dict(self.hit, feetXpx=95, distancePx=9))):
            with self.subTest(frame=frame), self.assertRaises(RuntimeError):
                waypoint_contact(frame, self.target, 1416)


class WaypointPlanTests(unittest.TestCase):
    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.labels = Path(folder.name) / "ground.json"
        self.labels.write_text(json.dumps({"lines": [
            {"sceneName": "Tutorial_01", "kind": "positive", "minimumWorldX": 31, "maximumWorldX": 42, "worldY": 11}
        ]}))
        self.pins = Path(folder.name) / "pins.json"
        self.points = [{"id": str(uuid4()), "scene": "Tutorial_01", "number": i, "world": [31 + i, 11]}
                       for i in range(1, 5)]
        self.pins.write_text(json.dumps(self.points))

    def test_preserves_requested_order_and_standard_benchmark_sizes(self):
        selected = pin_sequences("orders", self.pins, self.labels, [3, 1, 2])
        self.assertEqual([[point["number"] for point in route] for route in selected], [[3, 1, 2]])
        self.assertEqual(len(pin_sequences("orders", self.pins, self.labels)), 24)
        self.assertEqual(len(pin_sequences("pairs", self.pins, self.labels)), 120)

    def test_rejects_invalid_order_and_pin_outside_authored_floor(self):
        for requested in ([1], [1, 1], [1, 5]):
            with self.subTest(requested=requested), self.assertRaises(ValueError):
                pin_sequences("orders", self.pins, self.labels, requested)
        self.points[-1]["world"] = [45, 11]
        self.pins.write_text(json.dumps(self.points))
        with self.assertRaisesRegex(ValueError, "outside the authored King's Pass floors"):
            pin_sequences("pairs", self.pins, self.labels)

    def test_detector_seeded_ground_is_not_an_authored_waypoint_floor(self):
        labels = json.loads(self.labels.read_text())
        labels["lines"][0]["seededFromDetector"] = True
        self.labels.write_text(json.dumps(labels))
        with self.assertRaisesRegex(ValueError, "outside the authored King's Pass floors"):
            pin_sequences("orders", self.pins, self.labels)

    def test_library_check_plans_pairs_without_a_game_or_output_directory(self):
        directory = self.labels.parent
        connections = directory / "connections.json"
        connections.write_text('{"rooms": {}, "scenes": {}}')
        arguments = ["waypoint_practice.py", "pairs", "--check-library", "--standalone",
                     "--vision", str(directory / "vision"), "--labels", str(self.labels),
                     "--connections", str(connections), "--pins", str(self.pins)]
        original = {path.name: path.read_bytes() for path in directory.iterdir()}
        with (patch("sys.argv", arguments), patch.object(waypoint_practice.signal, "signal"),
              patch.object(waypoint_practice, "verify_actor", return_value="verified"),
              patch.object(waypoint_practice, "HackerGym") as worker,
              patch.object(waypoint_practice, "validate_standalone_game") as game, redirect_stdout(StringIO()) as result):
            self.assertEqual(waypoint_practice.main(), 0)
        self.assertFalse(json.loads(result.getvalue())["gameLaunched"])
        self.assertEqual(json.loads(result.getvalue())["trials"], 120)
        self.assertEqual({path.name: path.read_bytes() for path in directory.iterdir()}, original)
        worker.assert_not_called()
        game.assert_not_called()

    def test_resume_cli_keeps_failed_trials_and_retries_only_the_interrupted_seed(self):
        folder = self.labels.parent
        connections = folder / "connections.json"
        connections.write_text("{}")
        game = folder / "game"
        game.touch()
        output = folder / "report.json"
        arguments = ["waypoint_practice.py", "pairs", "--vision", str(folder / "vision"),
                     "--game", str(game), "--output", str(output), "--labels", str(self.labels),
                     "--connections", str(connections), "--pins", str(self.pins)]
        attempted = []

        def start(_env, _source, _target, seed):
            attempted.append(seed)
            if attempted == [600000, 600001]:
                raise KeyboardInterrupt
            return None, {"x": 32, "groundStart": {"x": 32}}

        def leg(_env, _limit):
            return {"reason": "death" if len(attempted) == 1 else "waypoint-arrived"}

        runtime = {"receiver": "receiver A"}
        with (patch.object(waypoint_practice.signal, "signal"),
              patch.object(waypoint_practice, "verify_actor", return_value="verified"),
              patch.object(waypoint_practice, "benchmark_runtime_reader", return_value=lambda: runtime),
              patch.object(waypoint_practice, "HackerGym") as worker,
              patch.object(waypoint_practice, "fresh", side_effect=start),
              patch.object(waypoint_practice, "leg", side_effect=leg),
              patch("sys.stderr", new_callable=StringIO), redirect_stdout(StringIO())):
            with patch("sys.argv", arguments), self.assertRaises(SystemExit) as interrupted:
                waypoint_practice.main()
            self.assertEqual(interrupted.exception.code, 130)
            partial = output.read_bytes()
            saved = json.loads(partial)["trials"]
            self.assertEqual([trial["seed"] for trial in saved], [600000])
            self.assertFalse(saved[0]["complete"])
            worker.return_value.close.assert_called_once()

            game.unlink()
            with patch("sys.argv", arguments + ["--resume", "--check-library"]), redirect_stdout(StringIO()) as checked:
                self.assertEqual(waypoint_practice.main(), 0)
            self.assertEqual(json.loads(checked.getvalue())["remainingTrials"], 119)
            self.assertEqual(output.read_bytes(), partial)
            worker.assert_called_once()

            game.touch()
            runtime = {"receiver": "receiver B"}
            with patch("sys.argv", arguments + ["--resume"]), self.assertRaises(SystemExit) as rejected:
                waypoint_practice.main()
            self.assertEqual(rejected.exception.code, 1)
            self.assertEqual(output.read_bytes(), partial)
            worker.assert_called_once()

            runtime = {"receiver": "receiver A"}
            with patch("sys.argv", arguments + ["--resume"]):
                self.assertEqual(waypoint_practice.main(), 0)
                self.assertEqual(waypoint_practice.main(), 0)
            self.assertEqual(worker.call_count, 2)
            self.assertEqual(attempted, [600000, 600001, *range(600001, 600120)])
            finished = json.loads(output.read_bytes())["trials"]
            self.assertEqual(finished[:1], saved)
            self.assertTrue(all(trial["complete"] for trial in finished[1:]))

    def test_rejects_changed_inputs_and_nonterminal_orders(self):
        output = self.labels.parent / "report.json"
        identity = waypoint_practice.benchmark_identity(SimpleNamespace(mode="orders", stage=0),
                                                        [self.points], 610000, 1000, "actor", {}, {"pinsSHA256": "pins"})
        planned = identity["plan"]["schedule"][0]
        row = dict(**planned, complete=False, groundStart={},
                   legs=[dict(source=planned["order"][0], target=planned["order"][1], reason="waypoint-arrived")])
        waypoint_practice.save_benchmark(output, dict(**identity, runtime={}, trials=[row]))
        with self.assertRaisesRegex(ValueError, "different authored"):
            waypoint_practice.read_benchmark(output, dict(identity, inputs={}))
        with self.assertRaisesRegex(ValueError, "different native actor"):
            waypoint_practice.read_benchmark(output, dict(identity, actorFiles={"runtime-policy.json": "new"}))
        with self.assertRaisesRegex(ValueError, "invalid outcome"):
            waypoint_practice.read_benchmark(output, identity)

    def test_runtime_change_mid_trial_leaves_report_at_last_saved_seed(self):
        output = self.labels.parent / "report.json"
        sequences = [self.points[:2]]
        identity = waypoint_practice.benchmark_identity(SimpleNamespace(mode="pairs", stage=0),
                                                        sequences, 600000, 1000, "actor", {}, {})
        report = dict(**identity, runtime={}, trials=[])
        waypoint_practice.save_benchmark(output, report)
        check_runtime = Mock(side_effect=[None, ValueError("Runtime changed")])
        with (patch.object(waypoint_practice, "fresh", return_value=(None, {"groundStart": {}})),
              patch.object(waypoint_practice, "leg", return_value={"reason": "waypoint-arrived"}),
              self.assertRaisesRegex(ValueError, "Runtime changed")):
            waypoint_practice.evaluate(Mock(), sequences, output, report, check_runtime)
        self.assertEqual(waypoint_practice.read_benchmark(output, identity)["trials"], [])
