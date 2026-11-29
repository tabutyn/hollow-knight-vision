using System.IO;
using System.Text.Json;
using HollowKnightVision.Windows.Core;
using HostProgram = HollowKnightVision.Windows.Host.Program;

internal static class VisualProductionReplayTests
{
    internal static void Run()
    {
        VerifyCommandHelp();
        Task.Run(Exercise).GetAwaiter().GetResult();
    }

    private static void VerifyCommandHelp()
    {
        using var output = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(output);
            Check(HostProgram.RunAsync(["--help"]).GetAwaiter().GetResult() == 0
                && output.ToString().Contains("--visual-replay-all-frames", StringComparison.Ordinal),
                "Host help must advertise the option to replay all archived captures.");
        }
        finally { Console.SetOut(original); }
        Console.WriteLine("PASS Windows Host help documents the all-frame replay option");
    }

    private static async Task Exercise()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hkv-production-visual-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            const int width = 320, height = 180;
            const double startedAt = 120;
            var pathId = Guid.NewGuid();
            var writer = new VisualReplayArchiveWriter(root, pathId,
                new Dictionary<string, string> { ["inputStartedAt"] = "120" }, maximumPendingImages: 76);
            var pixels = Texture(width, height);
            for (var index = 0; index < 76; index++)
            {
                var time = startedAt + index * .04;
                var generation = index < 70 ? 7UL : 8UL;
                var frame = new BgraFrame(width, height, width * 4, pixels, index, DateTimeOffset.UnixEpoch);
                writer.Append(frame, time, index == 75 ? double.NaN : time + .002, generation, width, index + 500);
                if (index is 1 or 75) continue;
                writer.RecordStage(new("visionStarted", time, generation));
                if (index is not (0 or 3 or 4 or 5 or 70))
                    writer.RecordGroundInput(new(time, generation, ExcludingRects: [[[0, 150], [50, 30]]],
                        ObservedPlayerBounds: index is 2 or (>= 59 and <= 69) ? [[141.5, 65.25], [20, 25]] : null,
                        HorizontalDrive: index == 6 ? -1 : null,
                        RecentJump: index is 6 or 9 ? false : index == 20 ? true : null,
                        WindowsMovementButtons: index is 6 or 7 or 14 ? null : InputButtons.Right));
                writer.RecordStage(new("visionCompleted", time, generation));
            }
            var archive = await writer.FinishAsync();
            RecordedInputPathEvent[] events =
            [
                new(.09, RecordedGameButton.Z, RecordedInputTransition.Pressed),
                new(.10, RecordedGameButton.Z, RecordedInputTransition.Released)
            ];
            var recorded = new RecordedInputPath(RecordedInputPath.CurrentSchemaVersion, pathId,
                DateTimeOffset.UnixEpoch, 4, null, null, null, events, trackingSamples: [], visualFrameArchive: archive);
            var source = new RecordedInputPathStore(root).Save(recorded);

            using var invalidOutput = new StringWriter();
            using var errors = new StringWriter();
            Task<int> RunHost(TextWriter output, params string[] args) =>
                HostProgram.RunAsync(args, standardOutput: output, standardError: errors,
                    normalRunner: _ => throw new InvalidOperationException("A visual replay tried to start live capture."));
            Check(await RunHost(invalidOutput, "--replay-visual-archive", source) == 64);
            var firstDirectory = Path.Combine(root, "first");
            Check(await RunHost(invalidOutput, "--replay-visual-archive", source, "--visual-replay-output", firstDirectory) == 1);
            Check(!Directory.Exists(firstDirectory), "A strict replay published a world for an incomplete archive.");

            using var firstOutput = new StringWriter();
            Check(await RunHost(firstOutput, "--replay-visual-archive", source, "--visual-replay-output", firstDirectory,
                "--visual-replay-allow-incomplete") == 0, errors.ToString());
            using var report = JsonDocument.Parse(firstOutput.ToString());
            var first = report.RootElement;
            Check(first.GetProperty("frames").GetInt32() == 74);
            Check(first.GetProperty("frameSchedule").GetString() == "visionFrames");
            Check(first.GetProperty("skippedBeforeVision").GetInt32() == 1);
            using var allOutput = new StringWriter();
            Check(await RunHost(allOutput, "--replay-visual-archive", source, "--visual-replay-output", Path.Combine(root, "all"),
                "--visual-replay-all-frames", "--visual-replay-frame-limit", "2", "--visual-replay-allow-incomplete") == 0, errors.ToString());
            using var all = JsonDocument.Parse(allOutput.ToString());
            Check(all.RootElement.GetProperty("frameSchedule").GetString() == "allFrames"
                && all.RootElement.GetProperty("frames").GetInt32() == 2 && all.RootElement.GetProperty("skippedBeforeVision").GetInt32() == 0);
            Check(first.GetProperty("missingFrameIndices").EnumerateArray().Single().GetInt32() == 75);
            Check(first.GetProperty("maskInputs").GetInt32() == 69);
            Check(first.GetProperty("carriedMaskInputs").GetInt32() == 2);
            Check(first.GetProperty("groundVerifiedFrames").GetInt32() > 0, "The source floor did not anchor the camera.");
            Check(first.GetProperty("committedFrames").GetInt32() > 0 && first.GetProperty("atlasTiles").GetInt32() > 0,
                "Replay did not use the durable atlas pipeline.");
            Check(File.Exists(first.GetProperty("worldSnapshotPath").GetString()));
            var world = new LiveWorldSessionStore(first.GetProperty("worldDirectory").GetString()!).Load().Snapshot;
            Check(world.Observations.Any(observation =>
                observation.ObservedPlayerBounds == new WorldRect(new(141.5, 65.25), new(20, 25))),
                "Committed observations must retain the exact body in image coordinates.");
            var trace = new RecordedInputPathStore().Load(first.GetProperty("outputPath").GetString()!);
            Check(trace.SourcePathId == pathId && trace.TrackingSamples.Count == 74 && trace.GroundTruthTrace.Count == 0,
                "The replay output is not an independent visual trace.");
            Check(trace.CoarseMotionTrace.Count == 74 && trace.CoarseMotionTrace.All(row => row.CoarsePoseRevision is not null)
                && trace.CoarseMotionTrace.Any(row => row.Input is
                    { GameplayEnabled: true, GroundTrackingReliable: true, HorizontalInput: 1, MotionGridAvailable: true }),
                "Visual replay must record its own solver inputs and revision on the replayed frames.");
            var rows = File.ReadLines(first.GetProperty("diagnosticsPath").GetString()!).ToArray();
            var byIndex = rows.Select(line =>
            {
                using var row = JsonDocument.Parse(line);
                return row.RootElement.Clone();
            }).ToDictionary(row => row.GetProperty("index").GetInt32());
            Check(byIndex.Count == 74 && !byIndex.ContainsKey(1));
            Check(byIndex[70].GetProperty("projectedWorldBasis").ValueKind == JsonValueKind.Null,
                "The first frame of a new capture must not inherit the previous world's projection.");
            Check(byIndex.Values.Zip(trace.TrackingSamples).All(pair =>
                pair.First.GetProperty("publishedCamera").GetProperty("x").GetDouble() == pair.Second.PublishedCameraX
                && pair.First.GetProperty("publishedCamera").GetProperty("y").GetDouble() == pair.Second.PublishedCameraY),
                "The frame diagnostics and the scored trace must expose the same projected camera.");
            Check(byIndex[4].GetProperty("maskAgeSeconds").GetDouble() is > .07 and < .09
                && byIndex[4].GetProperty("admitsTracking").GetBoolean(),
                "A short gap must reuse the last mask and keep admitting tracked imagery.");
            Check(byIndex[2].GetProperty("observedPlayerBounds").GetProperty("x").GetDouble() == 141.5
                && byIndex[4].GetProperty("observedPlayerBounds").ValueKind == JsonValueKind.Null,
                "Reusing an exclusion mask must not reuse the player measurement.");
            Check(byIndex[5].GetProperty("maskAgeSeconds").ValueKind == JsonValueKind.Null
                && !byIndex[5].GetProperty("admitsTracking").GetBoolean()
                && byIndex[70].GetProperty("maskAgeSeconds").ValueKind == JsonValueKind.Null,
                "Masks must expire after 100 ms and must not cross a capture generation.");
            InputButtons Movement(int index) => (InputButtons)byIndex[index].GetProperty("movementButtons").GetInt32();
            Check(Movement(3) == InputButtons.ActionZ && Movement(4) == InputButtons.ActionZ,
                "A jump tap between captures must suppress walked ground without reusing earlier movement.");
            Check(Movement(6) == InputButtons.Left && Movement(7) == InputButtons.ActionZ
                && Movement(14) == InputButtons.None,
                "Exact legacy input must override the jump fallback and the fallback must expire.");
            Check(Movement(20) == InputButtons.Right
                && byIndex[20].GetProperty("suppressesWalkedGroundForJump").GetBoolean(),
                "Exact Windows evidence must restore the cooldown separately from the held buttons.");
            Check(Movement(8) == InputButtons.Right
                && byIndex[8].GetProperty("suppressesWalkedGroundForJump").GetBoolean()
                && !byIndex[9].GetProperty("suppressesWalkedGroundForJump").GetBoolean(),
                "Older Windows samples need the event fallback until an exact cooldown state is available.");

            var altered = Path.Combine(root, "path-altered-receiver.json");
            var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(source))!.AsObject();
            data["groundTruthSamples"] = System.Text.Json.Nodes.JsonNode.Parse("""
                [{"offset":0.08,"receivedTimestamp":120.08,"sample":{"version":2,"type":"groundTruth",
                "sessionID":"84B83F30-D834-4DFC-AEE5-B3D96C232A2C","sequence":3,"unityFrame":502,
                "sceneName":"unrelated-room","heroAvailable":true,"heroX":9999,"heroY":9999,
                "cameraAvailable":true,"cameraX":9999,"cameraY":9999,
                "projectionPixelWidth":320,"projectionPixelHeight":180,"pixelsPerWorldUnitX":20,"pixelsPerWorldUnitY":20}}]
                """);
            File.WriteAllText(altered, data.ToJsonString());
            using var secondOutput = new StringWriter();
            var secondDirectory = Path.Combine(root, "second");
            Check(await RunHost(secondOutput, "--replay-visual-archive", altered, "--visual-replay-output", secondDirectory,
                "--visual-replay-allow-incomplete") == 0, errors.ToString());
            using var second = JsonDocument.Parse(secondOutput.ToString());
            foreach (var key in new[] { "visualDigest", "coarseVisualDigest", "worldDigest", "atlasDigest" })
                Check(first.GetProperty(key).GetString() == second.RootElement.GetProperty(key).GetString(),
                    $"Reference receiver telemetry changed {key}.");
            var scoredTracePath = second.RootElement.GetProperty("outputPath").GetString()!;
            var scoredTrace = new RecordedInputPathStore().Load(scoredTracePath);
            Check(scoredTrace.GroundTruthTrace.Count == 0,
                "An exact reference match was copied into the independent replay output.");
            var score = LowResolutionTraceEvaluator.Run(
                ["--evaluate-low-resolution-trace", scoredTracePath, "--low-resolution-reference", altered]);
            Check(score.ConnectedTrackingCamera.ExactFramePairs == 1,
                "The original recording's exact receiver match was not available during scoring.");
            using var wrongReference = new StringWriter();
            Check(await RunHost(wrongReference, "--evaluate-low-resolution-trace", scoredTracePath,
                "--low-resolution-reference", scoredTracePath) == 64,
                "A reference for a different recording was accepted.");
            Check(await RunHost(invalidOutput, "--replay-visual-archive", source, "--visual-replay-output", firstDirectory,
                "--visual-replay-allow-incomplete", "--visual-replay-frame-limit", "3") == 1);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static byte[] Texture(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var pattern = (x * 73 ^ y * 131) & 31;
            var value = (byte)(y < 94 ? 130 + pattern / 2 : y < 98 ? pattern / 4 : 6 + pattern);
            var offset = (y * width + x) * 4;
            pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = value;
            pixels[offset + 3] = 255;
        }
        return pixels;
    }

    private static void Check(bool condition, string message = "Visual production replay assertion failed.")
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
