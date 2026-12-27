import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from hkv_library_transfer import (EXIT_CONNECTIONS, EXIT_GROUND, EXIT_RECEIPT, GYM_CONNECTIONS, GYM_GROUND,
                                  GYM_WAYPOINTS, OBJECT_CATALOG, export_library, import_library)


class LibraryTransferTests(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.mac, self.windows = self.root / "mac", self.root / "windows"
        self.mac.mkdir()
        self.windows.mkdir()

    @staticmethod
    def write(root, name, value):
        target = root / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(value, encoding="utf-8")

    def round_trip(self, source, destination, name):
        bundle = self.root / f"{name}.hkvtraining"
        export_library(source, bundle)
        import_library(destination, bundle, "windows" if destination == self.windows else "mac")
        return bundle

    def test_skipped_versions_and_independent_edits_survive_round_trip(self):
        example = "labeling-v1/examples/first/image.png"
        self.write(self.mac, example, "first")
        self.write(self.mac, "atlas-states-v1/state.json", "atlas")
        self.write(self.mac, "bot-v1/demonstrations/clip/authored-ground.json", "atlas")
        self.write(self.mac, "bot-v1/demonstrations/clip/frames/image.png", "clip")
        self.write(self.mac, "training-v1/runtime-settings.json", "local runtime")
        initial = self.round_trip(self.mac, self.windows, "first")
        self.assertEqual((self.windows / example).stat().st_mtime_ns,
                         (self.mac / example).stat().st_mtime_ns)
        with ZipFile(initial) as archive:
            self.assertEqual(set(archive.namelist()), {example, "bot-v1/demonstrations/clip/frames/image.png",
                                                     "transfer.json"})
        self.write(self.mac, example, "second")
        export_library(self.mac, self.root / "skipped.hkvtraining")
        self.write(self.windows, "labeling-v1/examples/other/image.png", "windows")
        self.round_trip(self.mac, self.windows, "third")
        self.assertEqual((self.windows / example).read_text(), "second")
        self.round_trip(self.windows, self.mac, "fourth")
        self.assertEqual((self.mac / "labeling-v1/examples/other/image.png").read_text(), "windows")
        (self.windows / example).unlink()
        self.round_trip(self.windows, self.mac, "fifth")
        self.assertFalse((self.mac / example).exists())
        self.assertEqual((self.mac / "atlas-states-v1/state.json").read_text(), "atlas")

    def test_conflicts_and_checksum_failures_leave_the_library_unchanged(self):
        example = "labeling-v1/examples/first/manifest.json"
        added = "labeling-v1/examples/later/image.png"
        self.write(self.mac, example, "first")
        self.round_trip(self.mac, self.windows, "first")
        self.write(self.mac, example, "mac")
        self.write(self.windows, example, "windows")
        self.write(self.mac, added, "new screenshot")
        bundle = self.root / "conflict.hkvtraining"
        export_library(self.mac, bundle)
        with self.assertRaisesRegex(ValueError, "changed on both machines"):
            import_library(self.windows, bundle, "windows")
        self.assertEqual((self.windows / example).read_text(), "windows")
        self.assertFalse((self.windows / added).exists())

        corrupt = self.root / "corrupt.hkvtraining"
        with ZipFile(bundle) as original, ZipFile(corrupt, "w") as replacement:
            for item in original.infolist():
                replacement.writestr(item.filename, b"corrupt" if item.filename == added else original.read(item))
        target = self.root / "empty"
        target.mkdir()
        with self.assertRaisesRegex(ValueError, "checksum"):
            import_library(target, corrupt, "windows")
        self.assertFalse((target / "labeling-v1").exists())

    def test_stencil_and_skill_round_trip_keeps_both_atlases_private(self):
        capture = "menu-stencil-live-v1/captures/60987156-721f-4cb1-becc-ef84fb7a0a17"
        receipt = f"{capture}/capture.json"
        image = f"{capture}/image.png"
        actors = [f"bot-v1/skill-actors/{domain}/{skill}.json"
                  for domain in ("gameplay", "hacker") for skill in ("fight", "traverse")]
        for name in [receipt, image, *actors]:
            self.write(self.mac, name, "original " + name)
        excluded = ["atlas-states-v1/state.json", "atlas-waypoints-v1.json",
                    "hacker-atlas-v1/world/hacker.json", "live-world-v3/manifest.json",
                    f"{capture}/authored-ground.json", f"{capture}/atlas.png",
                    "menu-stencil-live-v1/captures/.staging-1/image.png",
                    "bot-v1/skill-actors/hacker/path-connections.json"]
        for name in excluded:
            self.write(self.mac, name, "mac only")
            self.write(self.windows, name, "windows only")
        bundle = self.round_trip(self.mac, self.windows, "mac-captures")
        with ZipFile(bundle) as archive:
            self.assertEqual(set(archive.namelist()), {receipt, image, *actors, "transfer.json"})
        for name in [receipt, image, *actors]:
            self.assertEqual((self.windows / name).read_bytes(), (self.mac / name).read_bytes())
        self.write(self.windows, actors[0], "retrained")
        self.write(self.mac, actors[1], "independent retraining")
        self.round_trip(self.windows, self.mac, "windows-skills")
        self.assertEqual((self.mac / actors[0]).read_text(), "retrained")
        self.assertEqual((self.mac / actors[1]).read_text(), "independent retraining")
        for name in excluded:
            self.assertEqual((self.mac / name).read_text(), "mac only")
            self.assertEqual((self.windows / name).read_text(), "windows only")

    def test_older_exporter_cannot_delete_training_files_it_never_exported(self):
        actor = "bot-v1/skill-actors/hacker/traverse.json"
        example = "labeling-v1/examples/first/image.png"
        self.write(self.mac, actor, "trained")
        self.write(self.mac, example, "original")
        self.round_trip(self.mac, self.windows, "shared")
        self.write(self.windows, example, "updated")
        current = self.root / "current.hkvtraining"
        export_library(self.windows, current)
        older = self.root / "older.hkvtraining"
        with ZipFile(current) as source, ZipFile(older, "w") as archive:
            header = json.loads(source.read("transfer.json"))
            header["schemaVersion"] = 1
            del header["snapshot"]["files"][actor]
            del header["modified"][actor]
            archive.writestr("transfer.json", json.dumps(header))
            archive.writestr(example, source.read(example))
        import_library(self.mac, older, "mac")
        self.assertEqual((self.mac / actor).read_text(), "trained")
        self.assertEqual((self.mac / example).read_text(), "updated")

    @staticmethod
    def custom_catalog(*objects):
        return json.dumps({"schemaVersion": 1, "objects": [
            {"identifier": f"world.{slug}", "name": name, "group": "world"}
            for slug, name in objects
        ]})

    def test_custom_classes_travel_with_labels_across_platforms(self):
        example = "labeling-v1/examples/custom/example.json"
        definition = self.custom_catalog(("amber-fixture", "Amber Fixture"), ("café-lamp", "Café Lamp"))
        self.write(self.mac, OBJECT_CATALOG, definition)
        self.write(self.mac, example, '{"classIdentifier": "world.café-lamp"}')
        bundle = self.round_trip(self.mac, self.windows, "custom")
        with ZipFile(bundle) as archive:
            manifest = json.loads(archive.read("transfer.json"))
            self.assertEqual(manifest["schemaVersion"], 6)
            self.assertIn(OBJECT_CATALOG, manifest["snapshot"]["files"])
        self.assertEqual(json.loads((self.windows / OBJECT_CATALOG).read_text(encoding="utf-8")), json.loads(definition))
        self.assertEqual((self.windows / example).read_bytes(), (self.mac / example).read_bytes())
        # Reformatting the same shared definitions on either platform is not a conflict.
        self.write(self.mac, OBJECT_CATALOG, self.custom_catalog(("café-lamp", "Café Lamp"),
                                                               ("amber-fixture", "Amber Fixture")))
        updated = self.custom_catalog(("amber-fixture", "Amber Fixture"), ("café-lamp", "Café Lamp"),
                                      ("stone-arch", "Stone Arch"))
        self.write(self.windows, OBJECT_CATALOG, updated)
        self.round_trip(self.windows, self.mac, "updated-classes")
        self.assertEqual(json.loads((self.mac / OBJECT_CATALOG).read_text(encoding="utf-8")), json.loads(updated))

    def test_legacy_bundle_shares_labels_without_touching_the_catalog(self):
        example = "labeling-v1/examples/custom/example.json"
        self.write(self.mac, example, "original")
        original = self.round_trip(self.mac, self.windows, "before-catalog")
        legacy = self.root / "legacy"
        import_library(legacy, original, "mac")
        definition = self.custom_catalog(("amber-fixture", "Amber Fixture"))
        self.write(self.mac, OBJECT_CATALOG, definition)
        self.round_trip(self.mac, self.windows, "with-catalog")

        self.write(legacy, example, "updated by earlier peer")
        bundle = self.root / "earlier-peer.hkvtraining"
        export_library(legacy, bundle)
        with ZipFile(bundle) as archive:
            self.assertEqual(json.loads(archive.read("transfer.json"))["schemaVersion"], 2)
        catalog = (self.windows / OBJECT_CATALOG).read_bytes()
        import_library(self.windows, bundle, "windows")
        self.assertEqual((self.windows / OBJECT_CATALOG).read_bytes(), catalog)
        self.assertEqual((self.windows / example).read_text(), "updated by earlier peer")

    def test_different_catalog_edits_preserve_the_receiver_and_its_labels(self):
        self.write(self.mac, OBJECT_CATALOG, self.custom_catalog(("amber-fixture", "Amber Fixture")))
        self.round_trip(self.mac, self.windows, "shared-catalog")
        self.write(self.mac, OBJECT_CATALOG, self.custom_catalog(("amber-fixture", "Amber Fixture"),
                                                               ("stone-arch", "Stone Arch")))
        local = self.custom_catalog(("amber-fixture", "Amber Fixture"), ("café-lamp", "Café Lamp"))
        self.write(self.windows, OBJECT_CATALOG, local)
        added = "labeling-v1/examples/new/example.json"
        self.write(self.mac, added, "new annotation")
        bundle = self.root / "catalog-conflict.hkvtraining"
        export_library(self.mac, bundle)
        with self.assertRaisesRegex(ValueError, f"changed on both machines: {OBJECT_CATALOG}"):
            import_library(self.windows, bundle, "windows")
        self.assertEqual((self.windows / OBJECT_CATALOG).read_text(encoding="utf-8"), local)
        self.assertFalse((self.windows / added).exists())

    def test_catalog_requires_version_six_and_valid_definitions(self):
        self.write(self.mac, OBJECT_CATALOG, self.custom_catalog(("amber-fixture", "Amber Fixture"),
                                                               ("amber-fixture", "Amber Fixture")))
        bundle = self.root / "invalid-catalog.hkvtraining"
        with self.assertRaisesRegex(ValueError, "duplicate custom object"):
            export_library(self.mac, bundle)
        self.assertFalse(bundle.exists())

        self.write(self.mac, OBJECT_CATALOG, self.custom_catalog(("amber-fixture", "Amber Fixture")))
        export_library(self.mac, bundle)
        downgraded = self.root / "downgraded-catalog.hkvtraining"
        with ZipFile(bundle) as original, ZipFile(downgraded, "w") as archive:
            header = json.loads(original.read("transfer.json"))
            header["schemaVersion"] = 5
            archive.writestr("transfer.json", json.dumps(header))
            archive.writestr(OBJECT_CATALOG, original.read(OBJECT_CATALOG))
        with self.assertRaisesRegex(ValueError, "catalogs require training bundle version 6"):
            import_library(self.windows, downgraded, "windows")
        self.assertFalse((self.windows / OBJECT_CATALOG).exists())

    def test_gym_export_includes_only_opted_in_authored_inputs(self):
        self.write(self.mac, GYM_GROUND, '{"schemaVersion": 2, "seededScenes": [], "lines": []}')
        self.write(self.mac, GYM_CONNECTIONS, '{"rooms": {}, "scenes": {}}')
        private = "hacker-atlas-v1/world/hacker.json"
        self.write(self.mac, private, "private map")
        regular = self.root / "regular.hkvtraining"
        export_library(self.mac, regular)
        with ZipFile(regular) as archive:
            self.assertEqual(set(archive.namelist()), {"transfer.json"})
            self.assertEqual(json.loads(archive.read("transfer.json"))["schemaVersion"], 2)
        bundle = self.root / "gym.hkvtraining"
        export_library(self.mac, bundle, include_gym_inputs=True)
        with ZipFile(bundle) as archive:
            self.assertEqual(set(archive.namelist()), {GYM_GROUND, GYM_CONNECTIONS, "transfer.json"})
            self.assertEqual(json.loads(archive.read("transfer.json"))["schemaVersion"], 4)
        import_library(self.windows, bundle, "windows")
        for name in (GYM_GROUND, GYM_CONNECTIONS):
            self.assertEqual((self.windows / name).read_bytes(), (self.mac / name).read_bytes())
        self.assertFalse((self.windows / private).exists())

    def test_ordinary_exports_preserve_last_shared_gym_inputs_and_remain_compatible(self):
        ground = '{"schemaVersion": 2, "seededScenes": [], "lines": []}'
        paths = '{"rooms": {}, "scenes": {}}'
        self.write(self.mac, GYM_GROUND, ground)
        self.write(self.mac, GYM_CONNECTIONS, paths)
        shared = self.root / "shared-gym.hkvtraining"
        export_library(self.mac, shared, include_gym_inputs=True)
        import_library(self.windows, shared, "windows")

        new_ground = '{"schemaVersion": 2, "seededScenes": ["Tutorial_01"], "lines": []}'
        self.write(self.mac, GYM_GROUND, new_ground)
        (self.mac / GYM_CONNECTIONS).unlink()
        example = "labeling-v1/examples/next/image.png"
        self.write(self.mac, example, "new training sample")
        bundle = self.round_trip(self.mac, self.windows, "without-gym")
        with ZipFile(bundle) as archive:
            payload = json.loads(archive.read("transfer.json"))
            self.assertEqual(payload["schemaVersion"], 2)
            for record in [payload["snapshot"], *payload["parents"]]:
                self.assertFalse({GYM_GROUND, GYM_CONNECTIONS}.intersection(record["files"]))
        self.assertEqual((self.windows / GYM_GROUND).read_text(), ground)
        self.assertEqual((self.windows / GYM_CONNECTIONS).read_text(), paths)
        self.assertTrue((self.windows / example).exists())

        updated = self.root / "updated-gym.hkvtraining"
        export_library(self.mac, updated, include_gym_inputs=True)
        import_library(self.windows, updated, "windows")
        self.assertEqual((self.windows / GYM_GROUND).read_text(), new_ground)
        self.assertFalse((self.windows / GYM_CONNECTIONS).exists())

    def test_concurrent_ground_and_link_edits_block_the_whole_gym_import(self):
        ground = '{"schemaVersion": 2, "seededScenes": [], "lines": []}'
        self.write(self.mac, GYM_GROUND, ground)
        self.write(self.mac, GYM_CONNECTIONS, '{"rooms": {}, "scenes": {}}')
        base = self.root / "gym-base.hkvtraining"
        export_library(self.mac, base, include_gym_inputs=True)
        import_library(self.windows, base, "windows")
        self.write(self.mac, GYM_GROUND, '{"schemaVersion": 2, "seededScenes": ["Town"], "lines": []}')
        local_paths = '{"rooms": {}, "scenes": {"Tutorial_01": []}}'
        self.write(self.windows, GYM_CONNECTIONS, local_paths)
        example = "labeling-v1/examples/next/image.png"
        self.write(self.mac, example, "unrelated label")

        bundle = self.root / "gym-conflict.hkvtraining"
        export_library(self.mac, bundle, include_gym_inputs=True)
        with self.assertRaisesRegex(ValueError, "ground or path connections differ"):
            import_library(self.windows, bundle, "windows")
        self.assertEqual((self.windows / GYM_GROUND).read_text(), ground)
        self.assertEqual((self.windows / GYM_CONNECTIONS).read_text(), local_paths)
        self.assertFalse((self.windows / example).exists())

    def test_gym_export_requires_authored_ground_with_a_supported_schema(self):
        bundle = self.root / "gym.hkvtraining"
        self.write(self.mac, GYM_CONNECTIONS, '{"rooms": {}, "scenes": {}}')
        with self.assertRaisesRegex(ValueError, "Add authored Atlas ground"):
            export_library(self.mac, bundle, include_gym_inputs=True)
        self.write(self.mac, GYM_GROUND, '{"schemaVersion": 1}')
        with self.assertRaisesRegex(ValueError, "Invalid Gym input"):
            export_library(self.mac, bundle, include_gym_inputs=True)
        self.assertFalse(bundle.exists())

    def gym_waypoint_bundle(self, name, points):
        if points is not None:
            self.write(self.mac, GYM_WAYPOINTS, json.dumps(points))
        bundle = self.root / f"{name}.hkvtraining"
        export_library(self.mac, bundle, include_gym_inputs=True)
        return bundle

    def test_waypoints_survive_ordinary_and_geometry_only_exchanges(self):
        ground = '{"schemaVersion": 2, "seededScenes": [], "lines": []}'
        self.write(self.mac, GYM_GROUND, ground)
        pin = {"id": "80000000-0000-4000-8000-000000000001", "scene": "Tutorial_01", "number": 1, "world": [4, 0]}
        other = dict(pin, id="80000000-0000-4000-8000-000000000002", scene="Town")
        initial = self.gym_waypoint_bundle("pins", [pin, other])
        with ZipFile(initial) as archive:
            self.assertEqual(json.loads(archive.read("transfer.json"))["schemaVersion"], 5)
        import_library(self.windows, initial, "windows")
        self.assertEqual(json.loads((self.windows / GYM_WAYPOINTS).read_bytes()), [pin, other])

        ordinary = self.round_trip(self.mac, self.windows, "without-atlas")
        with ZipFile(ordinary) as archive:
            payload = json.loads(archive.read("transfer.json"))
            self.assertEqual(payload["schemaVersion"], 2)
            for record in [payload["snapshot"], *payload["parents"]]:
                self.assertNotIn(GYM_WAYPOINTS, record["files"])

        (self.mac / GYM_WAYPOINTS).unlink()
        self.write(self.mac, GYM_GROUND, '{"schemaVersion": 2, "seededScenes": ["Tutorial_01"], "lines": []}')
        old = self.gym_waypoint_bundle("geometry-only", None)
        with ZipFile(old) as archive:
            payload = json.loads(archive.read("transfer.json"))
            self.assertEqual(payload["schemaVersion"], 4)
            for record in [payload["snapshot"], *payload["parents"]]:
                self.assertNotIn(GYM_WAYPOINTS, record["files"])
        import_library(self.windows, old, "windows")
        self.assertEqual(json.loads((self.windows / GYM_WAYPOINTS).read_bytes()), [pin, other])
        self.assertEqual((self.windows / GYM_GROUND).read_bytes(), (self.mac / GYM_GROUND).read_bytes())

        moved = self.gym_waypoint_bundle("moved-pins", [dict(pin, world=[8, 0])])
        import_library(self.windows, moved, "windows")
        self.assertEqual(json.loads((self.windows / GYM_WAYPOINTS).read_bytes()), [dict(pin, world=[8, 0])])
        import_library(self.windows, self.gym_waypoint_bundle("cleared-pins", []), "windows")
        self.assertEqual(json.loads((self.windows / GYM_WAYPOINTS).read_bytes()), [])

    def test_waypoint_conflict_preserves_geometry_and_training_files(self):
        ground = '{"schemaVersion": 2, "seededScenes": [], "lines": []}'
        self.write(self.mac, GYM_GROUND, ground)
        pin = {"id": "80000000-0000-4000-8000-000000000001", "scene": "Tutorial_01", "number": 1, "world": [4, 0]}
        import_library(self.windows, self.gym_waypoint_bundle("pins", [pin]), "windows")
        local = [dict(pin, world=[6, 0])]
        self.write(self.windows, GYM_WAYPOINTS, json.dumps(local))
        example = "labeling-v1/examples/next/image.png"
        self.write(self.mac, example, "unrelated label")
        self.write(self.mac, GYM_GROUND, '{"schemaVersion": 2, "seededScenes": ["Tutorial_01"], "lines": []}')
        bundle = self.gym_waypoint_bundle("changed-pins", [dict(pin, world=[8, 0])])
        with self.assertRaisesRegex(ValueError, "waypoints differ"):
            import_library(self.windows, bundle, "windows")
        self.assertEqual(json.loads((self.windows / GYM_WAYPOINTS).read_bytes()), local)
        self.assertEqual((self.windows / GYM_GROUND).read_text(), ground)
        self.assertFalse((self.windows / example).exists())

    def test_invalid_waypoints_and_downgraded_manifest_are_rejected(self):
        self.write(self.mac, GYM_GROUND, '{"schemaVersion": 2, "seededScenes": [], "lines": []}')
        pin = {"id": "80000000-0000-4000-8000-000000000001", "scene": "Tutorial_01", "number": 1, "world": [4, 0]}
        for points in ([pin, pin], [dict(pin, world=[float("nan"), 0])], [dict(pin, number=True)],
                       [pin, dict(pin, id="80000000-0000-4000-8000-000000000002")]):
            with self.subTest(points=points), self.assertRaisesRegex(ValueError, GYM_WAYPOINTS):
                self.gym_waypoint_bundle("invalid-pins", points)
        bundle = self.gym_waypoint_bundle("valid-pins", [pin])
        downgraded = self.root / "downgraded.hkvtraining"
        with ZipFile(bundle) as original, ZipFile(downgraded, "w") as replacement:
            for name in original.namelist():
                data = original.read(name)
                if name == "transfer.json":
                    header = json.loads(data)
                    header["schemaVersion"] = 4
                    data = json.dumps(header)
                replacement.writestr(name, data)
        with self.assertRaisesRegex(ValueError, "waypoints require training bundle version 5"):
            import_library(self.windows, downgraded, "windows")
        self.assertFalse((self.windows / GYM_GROUND).exists())

    def test_failed_commit_restores_replaced_files(self):
        example = "labeling-v1/examples/first/image.png"
        self.write(self.mac, example, "first")
        self.round_trip(self.mac, self.windows, "first")
        self.write(self.mac, example, "updated")
        bundle = self.root / "later.hkvtraining"
        export_library(self.mac, bundle)
        from os import replace

        def interrupted(source, target):
            if Path(source).name == "new-state.json":
                raise OSError("simulated publication failure")
            replace(source, target)

        with patch("hkv_library_transfer.os.replace", side_effect=interrupted):
            with self.assertRaisesRegex(OSError, "simulated"):
                import_library(self.windows, bundle, "windows")
        self.assertEqual((self.windows / example).read_text(), "first")
        import_library(self.windows, bundle, "windows")
        self.assertEqual((self.windows / example).read_text(), "updated")

    def expert_fixture(self):
        base = "bot-dae67cf1-3228-46ab-b51c-c93681f2a080"
        winner = "bot-120ac428-5223-4cbc-9fd4-c46f0701d720"
        dataset = f"bot-v1/training-runs/{base.removeprefix('bot-')}/dataset.npz"
        digest = hashlib.sha256(b"held-out observations and training observations").hexdigest()
        self.write(self.mac, dataset, "held-out observations and training observations")
        for version in (base, winner):
            folder = f"bot-v1/models/gameplay/{version}"
            manifest = {"botDomain": "gameplay", "datasetSHA256": digest}
            if version == winner:
                manifest["gymEvidence"] = {"base": base}
            self.write(self.mac, f"{folder}/manifest.json", json.dumps(manifest))
            self.write(self.mac, f"{folder}/training-result.json",
                       json.dumps(dict(nativeParity=True, modelDirectory=version)))
            self.write(self.mac, f"{folder}/model.zip", "published policy")
        self.write(self.mac, "bot-v1/models/gameplay/active.json", json.dumps({"directory": winner}))
        return dataset

    def test_portable_checkpoint_and_gym_winner_share_only_the_verified_base_dataset(self):
        dataset = self.expert_fixture()
        private = dataset.replace("dataset.npz", "demonstrations/evidence.png")
        unreferenced = "bot-v1/training-runs/88abda33-6dad-4b50-8bc7-32c9e0576401/dataset.npz"
        self.write(self.mac, private, "private run evidence")
        self.write(self.mac, unreferenced, "unfinished experiment")
        bundle = self.round_trip(self.mac, self.windows, "gym-base")
        with ZipFile(bundle) as archive:
            self.assertEqual(json.loads(archive.read("transfer.json"))["schemaVersion"], 3)
            self.assertEqual([name for name in archive.namelist() if name.startswith("bot-v1/training-runs/")], [dataset])
        self.assertEqual((self.windows / dataset).read_bytes(), (self.mac / dataset).read_bytes())
        self.assertFalse((self.windows / private).exists())

    def test_gym_transfer_retains_the_frozen_exit_inputs_for_the_expert_dataset(self):
        dataset = self.expert_fixture()
        run = dataset.removesuffix("/dataset.npz")
        labels, connections, receipt = (f"{run}/{name}" for name in (EXIT_GROUND, EXIT_CONNECTIONS, EXIT_RECEIPT))
        ground = json.dumps(dict(schemaVersion=2, lines=[], seededScenes=["Tutorial_01"]))
        self.write(self.mac, GYM_GROUND, json.dumps(dict(schemaVersion=2, lines=[], seededScenes=["Town"])))
        self.write(self.mac, labels, ground)
        links = json.dumps(dict(rooms={}, scenes={}))
        self.write(self.mac, connections, links)
        sidecar = f"{run}/exit-path-evidence/demo.json"
        evidence = dict(objective=dict(x=192.181, y=63.408),
                        labelsSHA256=hashlib.sha256(ground.encode()).hexdigest(),
                        connectionsSHA256=hashlib.sha256(links.encode()).hexdigest())
        self.write(self.mac, sidecar, json.dumps(dict(**evidence, rows=[{"private": True}])))
        bundle = self.root / "frozen-gym.hkvtraining"
        export_library(self.mac, bundle, include_gym_inputs=True)
        with ZipFile(bundle) as archive:
            self.assertEqual(json.loads(archive.read("transfer.json"))["schemaVersion"], 7)
            self.assertNotIn(sidecar, archive.namelist())
            self.assertEqual(json.loads(archive.read(receipt)),
                             dict(schemaVersion=1, datasetSHA256=hashlib.sha256((self.mac / dataset).read_bytes()).hexdigest(),
                                  **evidence))
        import_library(self.windows, bundle, "windows")
        self.assertEqual((self.windows / labels).read_text(), ground)
        self.assertEqual((self.windows / connections).read_text(), links)
        self.assertNotEqual((self.windows / GYM_GROUND).read_text(), ground)

        exported_again = self.root / "frozen-gym-again.hkvtraining"
        export_library(self.windows, exported_again, include_gym_inputs=True)
        with ZipFile(bundle) as source, ZipFile(exported_again) as transferred:
            for member in (labels, connections, receipt):
                self.assertEqual(transferred.read(member), source.read(member))
        ordinary = self.round_trip(self.mac, self.windows, "ordinary-after-gym")
        with ZipFile(ordinary) as archive:
            self.assertTrue({labels, connections, receipt}.isdisjoint(archive.namelist()))
        self.assertEqual((self.windows / labels).read_text(), ground)

        tampered = self.root / "frozen-gym-edited.hkvtraining"
        altered = (self.mac / GYM_GROUND).read_bytes()
        with ZipFile(bundle) as source, ZipFile(tampered, "w") as target:
            manifest = json.loads(source.read("transfer.json"))
            manifest["snapshot"]["files"][labels] = hashlib.sha256(altered).hexdigest()
            target.writestr("transfer.json", json.dumps(manifest))
            for member in source.namelist():
                if member != "transfer.json":
                    target.writestr(member, altered if member == labels else source.read(member))
        with self.assertRaisesRegex(ValueError, "do not match their expert dataset or geometry"):
            import_library(self.windows, tampered, "windows")
        self.assertEqual((self.windows / labels).read_text(), ground)

    def test_checkpoint_only_transfer_preserves_a_dataset_already_in_the_library(self):
        dataset = self.expert_fixture()
        self.round_trip(self.mac, self.windows, "with-expert-data")
        original = (self.mac / dataset).read_bytes()
        (self.windows / dataset).unlink()
        self.write(self.windows, "labeling-v1/examples/next/image.png", "new label")
        self.round_trip(self.windows, self.mac, "checkpoint-only")
        self.assertEqual((self.mac / dataset).read_bytes(), original)
        self.assertTrue((self.mac / "labeling-v1/examples/next/image.png").exists())

    def test_expert_dataset_must_match_the_published_checkpoint(self):
        dataset = self.expert_fixture()
        bundle = self.root / "expert.hkvtraining"
        export_library(self.mac, bundle)
        wrong = b"unrelated dataset"
        malformed = self.root / "wrong-expert.hkvtraining"
        with ZipFile(bundle) as original, ZipFile(malformed, "w") as replacement:
            transfer = json.loads(original.read("transfer.json"))
            transfer["snapshot"]["files"][dataset] = hashlib.sha256(wrong).hexdigest()
            replacement.writestr("transfer.json", json.dumps(transfer))
            for name in original.namelist():
                if name != "transfer.json":
                    replacement.writestr(name, wrong if name == dataset else original.read(name))
        with self.assertRaisesRegex(ValueError, "expert dataset does not match"):
            import_library(self.windows, malformed, "windows")
        self.assertFalse((self.windows / dataset).exists())
        self.write(self.mac, dataset, wrong.decode())
        with self.assertRaisesRegex(ValueError, "expert dataset does not match"):
            export_library(self.mac, self.root / "wrong-export.hkvtraining")
