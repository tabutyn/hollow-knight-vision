import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from hkv_library_transfer import export_library, import_library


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
        target.write_text(value)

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
