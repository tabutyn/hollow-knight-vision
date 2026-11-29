using System.IO;
using HollowKnightVision.Windows.Core;
using HostProgram = HollowKnightVision.Windows.Host.Program;

internal static class OfflineMenuCalibrationTests
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("hkv-offline-menu-").FullName;
        try
        {
            string examples = Path.Combine(root, "labeling-v1", "examples");
            string output = Path.Combine(root, "review", "menu-stencil-positions.json");
            var store = new LabelingExampleStore(examples);
            const int width = 160, height = 144;
            var data = new byte[width * height * 4];
            for (var i = 3; i < data.Length; i += 4) data[i] = 255;
            var annotations = new List<LabelingExampleAnnotation>();
            void Paint(string id, int x, int y, int w, int h, int pattern)
            {
                annotations.Add(new(Guid.NewGuid(), id, (double)x / width, (double)y / height, (double)w / width, (double)h / height));
                for (int dy = 0; dy < h; dy++)
                for (int dx = 0; dx < w; dx++)
                {
                    int index = ((y + dy) * width + x + dx) * 4;
                    byte value = (byte)(140 + (dx * 11 + dy * 19 + pattern * 23) % 110);
                    data[index] = data[index + 1] = data[index + 2] = value;
                }
            }
            var labels = LabelingContractCatalog.ScreenContexts.Single(c => c.Identifier == "options").Labels;
            int row = 0, selectedY = 0;
            foreach (var label in labels.Where(l => l.Identifier != "shared.select-decoration"))
            {
                int y = 7 + row * 16;
                Paint(label.Identifier, 64, y, 32, 7, row++);
                if (label.Identifier == "options.game") selectedY = y;
            }
            Paint("shared.select-decoration", 49, selectedY, 8, 7, 12);
            Paint("shared.select-decoration", 103, selectedY, 8, 7, 18);
            var frame = new BgraFrame(width, height, width * 4, data, 1, DateTimeOffset.UnixEpoch);
            var example = store.Save(frame, "options", annotations, languageIdentifier: "en");
            var captures = new MenuStencilLiveCaptureStore(MenuStencilLiveCaptureStore.RootForExamples(examples));
            captures.Save(frame, "options", "options.game", "Game", "fr");
            var args = new[] { "--calibrate-menu-stencils", "--menu-stencil-examples=" + examples, "--menu-stencil-calibration-output", output };
            using var log = new StringWriter();
            using var errors = new StringWriter();
            int Run(params string[] options) => HostProgram.RunAsync(options, standardOutput: log, standardError: errors).GetAwaiter().GetResult();
            void Require(bool value, string message)
            {
                if (!value) throw new Exception($"{message}\n{log}\n{errors}");
            }
            Require(Run(args) == 0 && log.ToString().Contains("measuredStates=1"), "Offline command failed to measure the selected row.");
            var scene = MenuStencilCalibration.Load(output)!.FindScene("options")!;
            var measured = scene.States.Single(s => s.Measured);
            Require(measured.SourceExampleIdentifier == example.Id && measured.SelectedIdentifier == "options.game"
                && measured.Matches.Count(m => m.Accepted && m.Role.StartsWith("selector-")) == 2,
                "The calibration must use the annotated example when only a foreign live capture exists.");
            Require(scene.Selectors.Any(s => !s.Measured && s.EvidenceCount == 0)
                && scene.Anchors.All(a => a.EvidenceCount > 0), "Measured anchors and derived rows lost their provenance.");
            var live = captures.Save(frame, "options", "options.game", "Game", "en");
            var blank = new BgraFrame(width, height, width * 4, new byte[data.Length], 2, DateTimeOffset.UnixEpoch);
            captures.Save(blank, "options", "shared.audio", "Audio", "en");
            Require(Run(args) == 0, "Offline calibration could not use the English capture library.");
            var updated = MenuStencilCalibration.Load(output)!.FindScene("options")!;
            Require(updated.States.Single(s => s.Measured).SourceExampleIdentifier is null, "English live capture did not take priority.");
            var rejected = updated.States.Single(s => s.SelectedIdentifier == "shared.audio");
            Require(!rejected.Measured && rejected.Matches.Count > 2 && rejected.Matches.All(m => !m.Accepted),
                "Weak full-screen matches must retain the rejected search audit.");
            File.WriteAllBytes(live.ImagePath, [0]);
            Require(Run(args) == 0 && MenuStencilCalibration.Load(output)!.FindScene("options")!.States
                .Single(s => s.Measured).SourceExampleIdentifier == example.Id, "Unreadable live capture prevented example fallback.");
            string unlabeledRoot = Path.Combine(root, "unlabeled", "labeling-v1", "examples");
            var unlabeled = new LabelingExampleStore(unlabeledRoot);
            unlabeled.Save(frame, "options", annotations.Select(a => a.ClassIdentifier == "shared.select-decoration"
                ? a with { Y = (selectedY + 8d) / height } : a), languageIdentifier: "en");
            Require(Run("--calibrate-menu-stencils", "--menu-stencil-examples", unlabeledRoot) == 0
                && MenuStencilCalibration.Load(MenuStencilCalibration.WritablePath(unlabeledRoot))!.FindScene("options")
                    is { Selectors.Count: 0, States.Count: 0 },
                "Decorations between labeled rows must not calibrate the nearest menu option.");
            var saved = File.ReadAllBytes(output);
            Require(Run("--calibrate-menu-stencils", "--menu-stencil-examples=" + Path.Combine(root, "missing"),
                "--menu-stencil-calibration-output=" + output) == 1 && File.ReadAllBytes(output).SequenceEqual(saved),
                "Failed regeneration changed a previous calibration.");
            Require(Run("--calibrate-menu-stencils", "--menu-stencil-examples=") == 64
                && !File.Exists(MenuStencilCalibration.WritablePath(examples)), "Offline calibration option handling changed user storage.");
            Console.WriteLine("PASS offline menu calibration measures saved pixels, prefers usable English captures and preserves report provenance");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
