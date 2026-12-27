using System.Runtime.InteropServices;
using System.Text.Json;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

internal static class HackerGymObservationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid Episode = Guid.Parse("9d19bd78-9ca6-4eba-a555-69fd2b66256c");

    internal static void Export(string directory)
    {
        Directory.CreateDirectory(directory);
        var document = new GroundTruthLineDocument
        {
            Lines = [new("Tutorial_01", -20, 30, 0, GroundTruthLineKind.Positive, false)],
            Walls = [new GroundTruthWorldLine("Tutorial_01", -4, -4, 0, GroundTruthLineKind.Wall, false) { EndWorldY = 4 }],
            Spikes = [new("Tutorial_01", -3.6, -3.1, 0, GroundTruthLineKind.Spike, false)],
            Doors = [new("Tutorial_01", 2, 3, 0, GroundTruthLineKind.Door, false)]
        };
        new GroundTruthLineStore(Path.Combine(directory, "labels.json")).Save(document);
        File.WriteAllLines(Path.Combine(directory, "frames.jsonl"), new[] { 0d, 0, 0, 1, 2, 2.5, 2.5, 3 }
            .Select((x, index) => JsonSerializer.Serialize(new
            {
                sample = Frame(index, x), previous = new[] { 2, 0, 0, 1 }, ticks = index * 6, health = index > 3 ? 6 : 5
            }, Json)));
    }

    internal static void TestFixedRouteAndCameraDropout()
    {
        var temporary = Directory.CreateTempSubdirectory("hkv-gym-encoder-");
        try
        {
            var work = temporary.FullName;
            Export(work);
            var labels = Path.Combine(work, "labels.json");
            var frames = File.ReadAllText(Path.Combine(work, "frames.jsonl"));
            var rows = Run(frames, labels, new(12, 1.28));
            if (rows.Length != 8 || !rows[0].GetProperty("pathReachable").GetBoolean()
                || rows[6].GetProperty("pathReachable").GetBoolean() || rows[6].TryGetProperty("input", out _)
                || rows[6].GetProperty("issues")[0].GetString() != "missing-camera")
                throw new InvalidOperationException("Reachability must come from a current camera and directed route.");
            Check(rows[0], "shared_path_dx", 1);
            Check(rows[0], "road_frontier", 0);
            Check(rows[0], "atlas_present", 1);
            Check(rows[0], "atlas_grid_present", 1);
            Check(rows[0], "health_fraction", 5 / 16f);
            Check(rows[0], "geo_cache_present", 1);
            Check(rows[0], "lifeblood_cocoon_present", 1);
            Check(rows[0], "marking_spike_known", 1);
            Check(rows[2], "blockade_direction", 1);
            Check(rows[4], "blockade_direction", 0);
            Check(rows[4], "previous_attack", 1);
            Check(rows[4], "health_fraction", 6 / 16f);
            Check(rows[7], "room_changed", 1);
            Check(rows[7], "previous_attack", 0);
            if (rows[3].GetProperty("pathProgress").GetDouble() <= 0 || rows[3].GetProperty("pathAlignment").GetDouble() <= 0)
                throw new InvalidOperationException("Progress must be backed by measured advance along the authored route.");

            var unreachable = Run(frames, labels, new(120, 90))[0];
            if (unreachable.GetProperty("pathReachable").GetBoolean())
                throw new InvalidOperationException("The encoder replaced an unreachable fixed objective.");
            Check(unreachable, "shared_path_present", 0);
            var defaultGoal = Run(frames, labels, null)[0];
            Check(defaultGoal, "road_frontier", 0);
            Check(defaultGoal, "road_distance", 600 / (4f * 192));
        }
        finally { temporary.Delete(recursive: true); }
    }

    internal static void TestDesktopRouteIsSharedOnlyWithExactlyMatchedVisualRows()
    {
        var folder = Directory.CreateTempSubdirectory("hkv-shared-bot-path-");
        try { CheckDesktopRoute(folder.FullName); }
        finally { folder.Delete(recursive: true); }
    }

    private static void CheckDesktopRoute(string root)
    {
        var labels = new GroundTruthLineDocument
        {
            Lines = [new("Tutorial_01", -20, 30, 0, GroundTruthLineKind.Positive, false),
                new("Other", -20, 30, 0, GroundTruthLineKind.Positive, false)]
        };
        var visit = new BotHackerVisit(labels);
        var size = new WorldSize(192, 128);
        var objective = new BotAtlasObjective("Tutorial_01", new(12, 1.28));
        var otherSide = new BotAtlasObjective("Tutorial_01", new(-2, 1.28));
        var replay = new InputPathRecorder();
        var recording = Guid.NewGuid();
        replay.Start(0, id: recording);
        replay.RecordInput(RecordedGameButton.Right, true, 0);
        var capture = new BotCaptureSession(root, "modded", "visual", 1, 0, labels, recording, paired: true);

        var first = Record(0, 0, objective);
        var moving = Record(1, 1, objective);
        var turned = Record(2, 1, otherSide);
        if (first.RoadHint?.Dx != 1 || moving.PathProgress is not > 0 || moving.PathAlignment is not > 0
            || turned.RoadHint?.Dx != -1 || turned.PathProgress != 0 || turned.PathAlignment is not null)
            throw new InvalidOperationException("Both domains should receive the current objective and only credit actual progress.");

        var missing = Frame(3, 1);
        if (visit.Observe(size, HackerFrameSynchronizer.Key(missing.UnityFrame - 1), missing, new(.32, .321, 1, 1, 0), InputButtons.Right, 3,
            objective: objective) is not null)
            throw new InvalidOperationException("The route borrowed a different rendered frame.");
        var afterGap = Record(4, 2, otherSide);
        if (afterGap.PathAlignment is not null)
            throw new InvalidOperationException("A missing match must interrupt movement credit.");
        var elsewhere = Frame(5, 2) with { SceneName = "Other" };
        var otherRoom = visit.Observe(size, HackerFrameSynchronizer.Key(elsewhere.UnityFrame), elsewhere,
            new(.52, .521, 1, 2, 0), InputButtons.Right, 5, objective: objective);
        if (otherRoom is not { RoadHint: null, AtlasView.Camera: [0, 0] })
            throw new InvalidOperationException("A different room cannot reuse the active target or the previous room's footprint.");

        var result = capture.FinishAsync(.8, replay.Stop(.8), completed: true).GetAwaiter().GetResult();
        foreach (var manifest in result.Published)
        {
            var events = Path.Combine(root, BotCaptureSession.DirectoryName(manifest.Id), "events.jsonl");
            using var line = JsonDocument.Parse(File.ReadLines(events).First());
            if (!line.RootElement.TryGetProperty("roadHint", out var hint) || hint.GetProperty("dx").GetDouble() != 1)
                throw new InvalidOperationException("The shared evidence was lost when the paired clip was saved.");
        }
        if (result.Published.Count != 2) throw new InvalidOperationException("Both routed clips must be published.");

        BotCaptureObservation Record(int index, double x, BotAtlasObjective target)
        {
            var sample = Frame(index, x) with { AtlasGameplayActive = true };
            var time = index * .1 + .02;
            var frame = new BgraFrame(192, 128, 768, new byte[192 * 128 * 4], index, DateTimeOffset.UnixEpoch.AddSeconds(time));
            var clock = new BotCaptureTiming(time, time + .001, 1, 1, 0);
            var exact = visit.Observe(size, HackerFrameSynchronizer.Key(sample.UnityFrame), sample, clock,
                InputButtons.Right, index, health: 5, objective: target)!;
            var detector = new LiveObjectDetectionBatch(
                [new ObjectDetection("game.playable-knight", new(.2, .3, .1, .22), .9f) { SourceFrameIdentifier = index }],
                index, (frame.ObservedAt - DateTimeOffset.UnixEpoch).TotalSeconds, 1, 0);
            var visual = BotObservationBuilder.Gameplay(frame, clock, detector, [new(90, new(1, 180))], [],
                terrainAnalyzed: true, new(10, 20), null, null, InputButtons.Right);
            var paired = visual.WithSharedHackerPath(exact);
            var stale = visual.WithSharedHackerPath(exact with { Generation = 2 });
            var vector = new BotObservationHistory(BotPolicyContract.LandingVersion)
                .Append(paired, new(2, 0, 0, 0), time + .01)!;
            var names = BotPolicyContract.Names(BotPolicyContract.LandingVersion)!.ToList();
            if (paired.RoadHint != exact.RoadHint || paired.PathProgress != exact.PathProgress || paired.PathAlignment != exact.PathAlignment
                || paired.Features != visual.Features || paired.AuthoredTerrain is not null || paired.AtlasView is not null
                || paired.MeasuredHealth is not null || paired.EnemyOutcomes is not null || stale.RoadHint is not null
                || vector[3 * names.Count + names.IndexOf("shared_path_dx")] != exact.RoadHint?.Dx)
                throw new InvalidOperationException("Game Play must get the exact shared route without borrowing receiver perception.");
            if (!capture.TryRecord(frame, paired, exact))
                throw new InvalidOperationException("The paired route clip rejected a fresh observation.");
            return exact;
        }
    }

    internal static void TestClearedHackerObjectiveUsesRegisteredFrontierAndCreditsTravelOnce()
    {
        var labels = new GroundTruthLineDocument { Lines = [new("Tutorial_01", 0, 25, 0, GroundTruthLineKind.Positive, false)] };
        var uncovered = new BotHackerVisit(labels);
        var visit = new BotHackerVisit(labels);
        var registeredCells = System.Collections.Immutable.ImmutableHashSet.CreateRange(Enumerable.Range(0, 9).Select(x => (x, 0)));
        var saved = new HackerAtlasRoom(Guid.NewGuid(), "Tutorial_01", new(700, 20), default)
        {
            BotCoverage = new(registeredCells, 0, 1),
            TerrainProjection = new(new(20, 20), new(10, 10))
        };
        var local = Observe(uncovered, 0, 1, automatic: true, registered: null);
        var restored = Observe(visit, 0, 1, automatic: true, registered: saved);
        if (local.RoadHint is not { Frontier: true, Dx: 1 } first || restored.RoadHint is not { Frontier: true, Dx: 1 } withArchive
            || withArchive.Distance - first.Distance < .3 || restored.PathAlignment is not null)
            throw new InvalidOperationException("After clearing the objective the new frontier must stay on seen ground, including saved Atlas cells.");

        var forward = Observe(visit, 1, 2, automatic: true, registered: saved);
        var backward = Observe(visit, 2, 1, automatic: true, registered: saved);
        if (forward.PathProgress is not > 0 || forward.PathAlignment is not > 0 || backward.PathProgress != 0 || backward.PathAlignment is not < 0)
            throw new InvalidOperationException("Only movement toward the previous frontier earns progress. Opposite movement earns negative alignment.");
        var fixedAgain = Observe(visit, 3, 1, automatic: false, registered: saved);
        var automaticAgain = Observe(visit, 4, 1, automatic: true, registered: saved);
        var repeated = Observe(visit, 5, 2, automatic: true, registered: saved);
        if (fixedAgain.RoadHint?.Frontier != false || automaticAgain.PathAlignment is not null || automaticAgain.RoadHint?.Frontier != true
            || repeated.PathProgress != 0 || repeated.PathAlignment is not > 0)
            throw new InvalidOperationException("Changing objectives must clear the movement sample without re-crediting the same directed travel.");

        var thinking = new BotHackerVisit(labels, includeThinkingRoutes: true);
        _ = Observe(thinking, 0, 4, automatic: false, registered: saved,
            objective: new BotAtlasObjective("Tutorial_01", new(1, 1.28)));
        if (thinking.ThinkingRoutes is not [{ Road.Frontier: true } frontier, { Road.Frontier: false } fixedRoute]
            || frontier.Objective == fixedRoute.Objective)
            throw new InvalidOperationException("Thinking must offer the registered frontier and the independent fixed route. "
                + string.Join(", ", thinking.ThinkingRoutes));
        _ = Observe(thinking, 1, 1, automatic: true, registered: saved);
        if (thinking.ThinkingRoutes is not [{ Road.Frontier: true }])
            throw new InvalidOperationException("A cleared fixed goal must leave a single traversal offer.");

        BotCaptureObservation Observe(BotHackerVisit observer, int index, double x, bool automatic,
            HackerAtlasRoom? registered, BotAtlasObjective? objective = null)
        {
            var sample = Frame(index, x) with { Grounded = true };
            var time = index * .1 + .02;
            return observer.Observe(new(192, 128), HackerFrameSynchronizer.Key(sample.UnityFrame), sample,
                new(time, time + .001, 1, 1, 0), InputButtons.Right, index, objective: objective,
                automaticObjective: automatic, registeredRoom: registered) ?? throw new InvalidOperationException("Missing test observation.");
        }
    }

    internal static void TestVisualCoverageDoesNotCreditMasksOrPlacementGaps()
    {
        var visit = new BotVisualAtlasCoverage();
        var size = new WorldSize(192, 128);
        var pose = new AtlasPoint(0, 0);
        visit.Register(pose, size, [new(0, 0, 64, 128)]);
        if (visit.View(pose, size, 1, null) is not { CoveredCells: 4, Health: null, EarnedCells: 0 })
            throw new InvalidOperationException("A footprint must omit hidden pixels and preserve unknown health.");
        visit.Register(new(64, 0), size, []);
        if (visit.View(new(64, 0), size, 2, 3) is not { CoveredCells: 6, Health: 3, EarnedCells: 2 })
            throw new InvalidOperationException("Measured motion should credit each newly exposed cell once.");
        visit.Interrupt();
        visit.Register(new(128, 0), size, []);
        if (visit.View(null, size, 3, 3) is not null
            || visit.View(new(128, 0), size, 3, 3) is not { CoveredCells: 8, EarnedCells: 2 })
            throw new InvalidOperationException("An unplaced frame cannot claim coverage or travel credit.");
        visit.Reset();
        if (visit.View(pose, size, 4, 3) is not null)
            throw new InvalidOperationException("A new room cannot inherit old visible cells.");
    }

    internal static void TestSignedRouteMotionClearsAtObjectiveAndTrackingChanges()
    {
        var labels = new GroundTruthLineDocument { Lines = [new("Tutorial_01", 0, 25, 0, GroundTruthLineKind.Positive, false)] };
        var visit = new BotHackerVisit(labels);
        var right = new BotAtlasObjective("Tutorial_01", new(8, 1.28));
        var left = new BotAtlasObjective("Tutorial_01", new(0, 1.28));
        const double knightHeight = 26;

        Check(AlignmentAt(0, 1.5, right), null);
        Check(AlignmentAt(1, 1.8, right), 6 / knightHeight);
        Check(AlignmentAt(2, 1.8, right), 0);
        Check(AlignmentAt(3, 1.6, right), -4 / knightHeight);
        Check(AlignmentAt(4, 1.5, left), null);
        Check(AlignmentAt(5, 1.25, left), 5 / knightHeight);
        if (Observe(6, 1.15, left) is { PathAlignment: not null } or { RoadHint: not null })
            throw new InvalidOperationException("A missing camera cannot supply alignment or guidance.");
        Check(AlignmentAt(7, 1, left), null);
        Check(AlignmentAt(13, .5, left), null);
        Check(AlignmentAt(14, .4, left), 2 / knightHeight);

        double? AlignmentAt(int index, double x, BotAtlasObjective target) =>
            (Observe(index, x, target) ?? throw new InvalidOperationException($"Missing observation at route step {index}.")).PathAlignment;

        BotCaptureObservation? Observe(int index, double x, BotAtlasObjective target)
        {
            // Frame six drops the camera and all other frames carry measured actor and camera positions.
            var sample = Frame(index, x) with { Grounded = true };
            var time = index * .1 + .02;
            return visit.Observe(new(192, 128), HackerFrameSynchronizer.Key(sample.UnityFrame), sample,
                new(time, time + .001, 1, 1, 0), InputButtons.Left, index, objective: target);
        }

        static void Check(double? actual, double? expected)
        {
            if (expected is { } value ? actual is null || Math.Abs(actual.Value - value) > .000001 : actual is not null)
                throw new InvalidOperationException($"Expected path alignment {expected?.ToString() ?? "absent"}, got {actual?.ToString() ?? "absent"}.");
        }
    }

    private static JsonElement[] Run(string frames, string labels, AtlasPoint? goal)
    {
        using var input = new StringReader(frames);
        using var output = new StringWriter();
        HackerGymObservationEncoder.Run(BotPolicyContract.LandingVersion, labels, input, output, fixedObjective: goal);
        return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    }

    private static void Check(JsonElement row, string name, float expected)
    {
        var names = BotPolicyContract.Names(BotPolicyContract.LandingVersion)!;
        var input = MemoryMarshal.Cast<byte, float>(Convert.FromBase64String(row.GetProperty("input").GetString()!));
        var index = Array.IndexOf(names.ToArray(), name);
        if (input.Length != names.Count * BotRecordingContract.HistoryLength || index < 0
            || Math.Abs(input[3 * names.Count + index] - expected) > .000001)
            throw new InvalidOperationException($"Incorrect Hacker Gym feature {name}.");
    }

    internal static void TestWaypointUsesFirstMeasuredKnightSize()
    {
        var labels = new GroundTruthLineDocument
        {
            Lines = [new("Tutorial_01", -20, 30, 0, GroundTruthLineKind.Positive, false)]
        };
        var visit = new BotHackerVisit(labels, includeThinkingRoutes: true);
        var saved = new BotAtlasObjective("Tutorial_01", new(15, 0), SavedFloor: true);
        var first = Frame(0, 0, 640, 360);
        var wide = first with { Actors = first.Actors! with { Hero = first.Actors!.Hero! with { Width = 19.5 } } };
        void Measure(ReceiverGroundTruthSample sample, int generation, int radius)
        {
            var time = sample.UnityRealtime;
            var row = visit.Observe(new(640, 360), HackerFrameSynchronizer.Key(sample.UnityFrame), sample,
                new(time, time, generation, 1, 0), default, (int)sample.UnityFrame, 5, saved);
            if (row?.RoadHint is null || visit.ThinkingPosition?.ArrivalRadius != radius)
                throw new InvalidOperationException("The waypoint graph must retain the first measured size until reset.");
        }
        Measure(wide, 1, 10);
        Measure(Frame(1, 1, 640, 360), 1, 10);
        Measure(Frame(2, 2, 640, 360), 2, 5);
    }

    internal static void TestNineHeadWaypointActor()
    {
        var root = Directory.CreateTempSubdirectory("hkv-waypoint-gym-");
        try
        {
            Export(root.FullName);
            var links = Path.Combine(root.FullName, "links.json");
            File.WriteAllText(links, """{"rooms":{},"scenes":{}}""");
            var points = Path.Combine(root.FullName, "points.json");
            var store = new AtlasWaypointStore(points);
            var pins = new[] { new AtlasPoint(0, 0), new(15, 0), new(15, 100) }
                .Select((point, i) => new AtlasWaypoint(Guid.NewGuid(), "Tutorial_01", i + 1, point)).ToArray();
            store.Update(store.Load(), pins);
            if (!store.Load().SequenceEqual(pins)) throw new InvalidOperationException("The desktop waypoint store lost world coordinates.");
            var names = BotPolicyContract.Names(BotPolicyContract.CameraVelocityVersion)!;
            int[] sizes = [3,3,2,2,2,2,2,2,2];
            int[] expected = [2,1,1,0,1,0,1,0,1];
            var biases = sizes.SelectMany((n,i) => Enumerable.Range(0,n).Select(j => j == expected[i] ? 2f : -2f)).ToArray();
            var width = names.Count * BotRecordingContract.HistoryLength;
            File.WriteAllBytes(Path.Combine(root.FullName, "model.zip"), [1, 2, 3]);
            static string Digest(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            var sourceHash = Digest([1, 2, 3]);
            var actor = Path.Combine(root.FullName, "runtime-policy.json");
            File.WriteAllText(actor, JsonSerializer.Serialize(new { schemaVersion = 1, observationSchemaVersion = 17,
                featureNames = names, historyLength = 4, actionSizes = sizes, sourceCheckpointSHA256 = sourceHash,
                traverseInputFrame = "frontierRelative", layers = new[] { new { inputSize = width, outputSize = 20,
                    weights = new float[width * 20], biases, activation = "linear" } } }));
            File.WriteAllText(Path.Combine(root.FullName, "runtime-manifest.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1, policyFile = "runtime-policy.json",
                policySHA256 = Digest(File.ReadAllBytes(actor)), sourceCheckpointSHA256 = sourceHash
            }));
            var sample = Frame(0,0,640,360);
            var requests = Enumerable.Range(1,3).Select(target => JsonSerializer.Serialize(new { sample,
                previous = new int[9], ticks = 0, health = 5, target }, Json));
            using var response = new StringWriter();
            WaypointGymEvaluator.Run(Path.Combine(root.FullName, "labels.json"), links, points, actor, 720000,
                new StringReader(string.Join('\n', requests)), response);
            var rows = response.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            if (rows.Length != 3 || rows[0].GetProperty("status").GetString() != "arrived"
                || rows[1].GetProperty("status").GetString() != "acting" || !rows[1].GetProperty("buttons").Deserialize<int[]>()!.SequenceEqual(expected)
                || rows[2].GetProperty("status").GetString() != "no-target-floor")
                throw new InvalidOperationException($"Waypoint arrival, retarget or nine-head output differs: {response}");
            var ground = new GroundTruthLineStore(Path.Combine(root.FullName, "labels.json")).Load();
            var calibration = new AtlasPathCalibration("waypoint-room", "Tutorial_01", default, new(20, 20));
            var graph = AuthoredAtlasGraph.Build(ground, calibration, new(links));
            var offset = new AtlasPoint(400, 600);
            var placement = new HackerObjectivePlacement("Tutorial_01", offset, calibration.Scale, graph);
            if (AtlasWaypoint.SnapToGround(new(700, 600 + graph.KnightHeight), 2, placement) != pins[1].World)
                throw new InvalidOperationException("A waypoint clicked on the raised path must save grounded room coordinates.");
            var visit = new BotHackerVisit(ground, new(links), includeThinkingRoutes: true);
            var playback = new BotWaypointPlayback(pins[1], BotTraverseActor.Load(root.FullName, 720000));
            var moving = ReadLive(sample, .1);
            if (moving.Update.Decision is not { } move || !move.Action.Values.SequenceEqual(expected) || move.Deadline <= .101)
                throw new InvalidOperationException("Live seeking did not issue the same nine physical controls as Gym.");
            var arriving = ReadLive(Frame(1, 15, 640, 360), .2);
            if (arriving.StopReason != "waypoint-arrived" || arriving.Update.Decision is not null)
                throw new InvalidOperationException("Grounded live arrival must stop without a control decision.");
            var stale = ReadLive(sample, .3, .9);
            if (stale.Update.Decision is not null) throw new InvalidOperationException("A stale frame extended the waypoint lease.");

            (BotPlaybackUpdate Update, string? StopReason) ReadLive(ReceiverGroundTruthSample camera, double captured, double? now = null)
            {
                camera = camera with { Actors = camera.Actors! with { HeroHealth = 5 }, AtlasGameplayActive = true };
                var image = new BgraFrame(640, 360, 640 * 4, new byte[640 * 360 * 4], camera.UnityFrame, DateTimeOffset.UtcNow);
                var marker = HackerFrameSynchronizer.Key(camera.UnityFrame);
                var match = new HackerMatchedFrame(new(marker, image, captured, true), camera, captured);
                var row = visit.Observe(new(640, 360), marker, camera, new(captured, captured, 1, 1, 0),
                    InputButtons.None, 1, objective: pins[1].Objective);
                return playback.Evaluate(row, match, visit, InputButtons.None, now ?? captured + .001);
            }
            var saved = JsonSerializer.Deserialize<GymSavedWaypoint[]>(File.ReadAllText(points), Json)!;
            var hit = new GymWaypointContact(4, 298, 0, 300, 0, 2);
            var receipt = new GymWaypointReceipt(saved[1].Id, hit);
            var settled = Frame(1, 0, 640, 360) with { Grounded = false, WaypointArrival = receipt };
            string Request(ReceiverGroundTruthSample s, int tick, int goal) =>
                JsonSerializer.Serialize(new { sample = s, ticks = tick, previous = new int[9], health = 5, waypoint = saved[goal] }, Json);
            using var normal = new StringWriter();
            HackerGymObservationEncoder.Run(17, Path.Combine(root.FullName, "labels.json"),
                new StringReader(string.Join('\n', Request(sample, 0, 1), Request(settled, 6, 1), Request(settled, 6, 0))),
                normal, links, directional: true, actor: BotTraverseActor.Load(root.FullName, 720000));
            var measured = normal.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            if (measured[0].GetProperty("input").GetBytesFromBase64().Length != width * sizeof(float)
                || !measured[0].GetProperty("physicalAction").Deserialize<int[]>()!.SequenceEqual(expected)
                || measured[1].GetProperty("waypointContact").GetProperty("tick").GetInt32() != 4
                || measured[1].GetProperty("groundedAtWaypoint").GetBoolean()
                || measured[2].TryGetProperty("waypointContact", out _))
                throw new InvalidOperationException("The shared Gym encoder lost or reused a within-step arrival.");
            var episode = new GymWaypointEpisode(17, Path.Combine(root.FullName, "labels.json"), links, null,
                null, true, "frontierRelative");
            episode.Observe(sample, 0, 5, new int[9], saved[1], true);
            var lostCamera = episode.Observe(settled with { CameraAvailable = false }, 6, 5, expected, saved[1], true);
            if (lostCamera.Status != "arrived" || lostCamera.Contact != hit || lostCamera.AtEndpoint)
                throw new InvalidOperationException("Loss of the endpoint camera erased a measured grounded contact.");
            foreach (var invalid in new[] { receipt with { Id = saved[0].Id }, receipt with { Contact = hit with { Tick = 0 } },
                receipt with { Contact = hit with { Tick = 7 } }, receipt with { Contact = hit with { DistancePx = 3 } },
                receipt with { Contact = hit with { FeetXpx = 290, DistancePx = 10 } } })
            {
                try { invalid.Verify(saved[1].Id, 0, 6, 5); }
                catch (InvalidDataException) { continue; }
                throw new InvalidOperationException("Invalid waypoint receipt was accepted.");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    internal static void TestCompactTraverseReflectsBeforeProjection()
    {
        var root = Directory.CreateTempSubdirectory("hkv-compact-traverse-");
        try
        {
            var names = BotPolicyContract.Names(BotPolicyContract.CameraVelocityVersion)!.ToArray();
            var rawWidth = names.Length * BotRecordingContract.HistoryLength;
            var road = rawWidth - names.Length + Array.IndexOf(names, "road_dx");
            var features = new float[rawWidth];
            features[road] = -.5f;
            var full = BotTraverseActor.Load(WriteActor("full", null), 1234);
            var compact = BotTraverseActor.Load(WriteActor("compact", [road]), 1234);
            var greedy = compact.Greedy(features);
            if (!greedy.SequenceEqual(full.Greedy(features)) || greedy[0] != 1 || greedy[2] != 0)
                throw new InvalidOperationException("Compact Traverse did not read its saved raw input column.");
            var left = new ThinkingRoute("Pass", new(-60, 0), new(-20, 0), new(-.5, .7, .1, .4, true));
            var reflected = compact.Decide(features, left, "Pass", new(0, 0), 5, 0);
            if (!reflected.SequenceEqual(full.Decide(features, left, "Pass", new(0, 0), 5, 0))
                || reflected[0] != 1 || reflected[2] != 1)
                throw new InvalidOperationException("Compact Traverse must reflect the full history before selecting columns.");
            try { _ = BotTraverseActor.Load(WriteActor("duplicate", [road, road]), 1234); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Compact Traverse accepted a duplicate column.");

            string WriteActor(string name, int[]? columns)
            {
                var inputSize = columns?.Length ?? rawWidth;
                var slot = columns is null ? road : 0;
                var weights = new float[inputSize * 20];
                weights[inputSize + slot] = -1;
                weights[2 * inputSize + slot] = 1;
                weights[6 * inputSize + slot] = -1;
                weights[7 * inputSize + slot] = 1;
                var path = Path.Combine(root.FullName, name + ".json");
                File.WriteAllText(path, JsonSerializer.Serialize(new
                {
                    schemaVersion = columns is null ? 1 : 2, observationSchemaVersion = BotPolicyContract.CameraVelocityVersion,
                    featureNames = names, historyLength = BotRecordingContract.HistoryLength, actionSizes = BotTraverseActor.HeadSizes,
                    inputColumns = columns, traverseInputFrame = "frontierRelative", sourceCheckpointSHA256 = new string('0', 64),
                    layers = new[] { new { inputSize, outputSize = 20, weights, biases = new float[20], activation = "linear" } }
                }));
                return path;
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static ReceiverGroundTruthSample Frame(int index, double heroX, int width = 192, int height = 128)
    {
        var scale = 20 + index * .000013;
        const double heroY = 1.28;
        const double cameraY = 2;
        var cameraX = index * .15;
        ReceiverActorState Actor(int id, string name, double x, double y, double w, double h) =>
            new(id, name, (x - cameraX) * scale + width / 2d, (y - cameraY) * scale + height / 2d, w * scale, h * scale);
        var hero = Actor(1, "Knight", heroX, heroY, .5, heroY);
        return new(ReceiverProtocol.ControlVersion, "groundTruth", Episode, (ulong)index, index * 6, index * .1,
            "Tutorial_01", true, heroX, heroY, 0, index >= 3 ? 8.3 : 0, 0, true, true, index != 6,
            cameraX, cameraY, 0, cameraX, cameraY, 0, height / (2 * scale), scale, scale, hero.ScreenX, hero.ScreenY, width, height, width, height)
        {
            Actors = new(1, hero, [Actor(2, "Crawlid", heroX + 2.5, .5, .6, .8)],
                [Actor(3, "Geo", heroX + .9, .3, .2, .4)], [Actor(4, "Cocoon", heroX + 1.25, 1.4, .5, .5)])
        };
    }
}
