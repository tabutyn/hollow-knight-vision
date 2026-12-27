using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Windows.Host;

public sealed record GameplayAtlasMap(
    int TileSize,
    IReadOnlyList<AtlasTileSnapshot> Tiles,
    LiveWorldGroundProjection Geometry,
    long PlacedFrames);

public sealed record GameplayGroundFrame(BgraFrame Image, long Generation, string Room, long CoordinateEpoch,
    string PoseSource, GroundHypothesisTrackingResult Tracking);

public sealed record GameplayReplayObservation(AtlasPoint Camera, bool Admitted, bool GroundVerified,
    bool WorldReady, GameplaySceneMasks Masks, bool RecentJump, GameplayTrackedFrame Tracking,
    FrameSignalProfile Signal, int RoomId, ulong RoomRevision, string RecoveryState, bool AtlasWriteAllowed);

public sealed record GameplayAtlasReading(string Status, GameplayAtlasMap Map, GameplayPathView? Paths)
{
    public GameplayGroundFrame? GroundFrame { get; init; }
    public GameplayReplayObservation? ReplayObservation { get; init; }
}

/// <summary>Tracks captured pixels and commits measured camera placement to a durable Gameplay world.</summary>
public sealed class GameplayAtlasCapture
{
    private readonly WindowsLiveWorldPipeline world;
    private readonly VisualGameplayTracker camera = new();
    private readonly GameplayTrackingPipeline tracking;
    private readonly GameplayFrameAdmission admission = new();
    private readonly LowResolutionRoomMotionTracker coarseMotion = new();
    private Func<BgraFrame, AutoNavigationRunner.StartupStencilEvidence> stencils;
    private readonly Func<BgraFrame, IReadOnlyList<ObjectDetection>> detect;
    private readonly LiveObjectDetectionPipeline objects = new();
    private readonly JumpContactGate jump = new();
    private readonly Dictionary<AtlasTileCoordinate, AtlasTileSnapshot> tiles = [];
    private GroundTruthAtlasMosaic raster;
    private LiveGameStatusPipeline status = new(startsInGameplay: true);
    private long? generation;
    private double lastTimestamp = double.NegativeInfinity;
    private bool lostTracking;
    private (WindowsLiveWorldFrame Frame, WindowsLiveWorldPipelineResult Result)? publication;
    private long rasterRevision;

    public GameplayAtlasCapture(string worldDirectory, string supportRoot,
        Func<BgraFrame, IReadOnlyList<ObjectDetection>> detect, GroundFrameAudits? groundAudits = null)
    {
        WorldDirectory = Path.GetFullPath(worldDirectory);
        this.detect = detect;
        tracking = new(camera, new(), deterministicGlobalSearch: true, groundAudits: groundAudits);
        stencils = AutoNavigationRunner.CreateGymStencilSource(supportRoot);
        world = new(WorldDirectory);
        if (world.LastError is { } error) throw new InvalidDataException(error);
        var store = new LiveWorldSessionStore(WorldDirectory);
        var snapshot = store.Load().Snapshot;
        raster = WindowsLiveWorldPipeline.RebuildAtlas(snapshot, store.Source, pixelsPerWorldUnit: 1,
            tileSize: 256, WindowsLiveWorldPipeline.RestorePortableRoomTopology(WorldDirectory, snapshot, repair: false));
        Map = UpdateMap(replace: true);
    }

    public string WorldDirectory { get; }
    public GameplayAtlasMap Map { get; private set; }

    public void ReloadStencils(string supportRoot) => stencils = AutoNavigationRunner.CreateGymStencilSource(supportRoot);

    public GameplayAtlasReading Observe(BgraFrame frame, double timestamp, long captureGeneration, InputButtons? movement = null,
        VisualReplayGroundInput? recordedMasks = null, bool measureReplay = false)
    {
        if (!double.IsFinite(timestamp) || captureGeneration < 0)
            throw new ArgumentOutOfRangeException(nameof(timestamp));
        if (generation != captureGeneration)
        {
            tracking.Reset();
            coarseMotion.Reset();
            jump.Reset();
            status = new(startsInGameplay: true);
            lostTracking = raster.TileCount > 0;
            publication = null;
            generation = captureGeneration;
            lastTimestamp = double.NegativeInfinity;
        }
        if (timestamp <= lastTimestamp) return new("Waiting for a fresh frame", Map, null);
        lastTimestamp = timestamp;
        var signal = FrameRegionRenderer.SignalProfile(frame);
        var localCoarseMotion = coarseMotion.Observe(signal.MotionGrid, timestamp);
        var useSavedMasks = recordedMasks is not null;
        LiveGameStatus? recognized = null;
        GameplaySceneMasks masks;
        if (useSavedMasks)
        {
            masks = VisualReplayGroundInput.RestoreMasks(recordedMasks, frame);
        }
        else
        {
            var stencil = stencils(frame);
            var captureTime = (frame.ObservedAt - DateTimeOffset.UnixEpoch).TotalSeconds;
            var detections = LiveObjectDetectionSnapshot.Empty;
            recognized = status.Observe(stencil.Menu, stencil.Hud, timestamp,
                CreditsVisualSignature.IsLikelyCredits(frame), signal.HasGameplaySignal ? Infer : null).Status;
            masks = GameplaySceneMasks.Create(frame, detections, stencil.Hud, captureGeneration);

            IReadOnlyList<ObjectDetection> Infer()
            {
                objects.Accept(detect(frame), frame, captureGeneration);
                detections = objects.Snapshot(captureGeneration, captureTime);
                return detections.MeasuredBatch?.Detections ?? [];
            }
        }
        var admitted = admission.Observe(signal, useSavedMasks || recognized?.IsGameplay == true, captureGeneration);
        if (admitted.ResetMotionReference) tracking.ResetMotionReference();
        var prepared = tracking.Prepare(frame, masks, admitted.AdmitsTracking,
            tuning: recordedMasks?.Tuning, semanticTuning: recordedMasks?.SemanticTuning);
        var recentJump = recordedMasks?.RecentJump ?? jump.Observe(
            movement is { } buttons && (buttons & InputButtons.ActionZ) != 0, timestamp);
        var tracked = tracking.Track(frame, prepared, masks.GroundKnight, admitted, signal, timestamp,
            captureGeneration, knownRoom: null, raster.TileCount > 0, movement,
            resetWorldCoordinatesForCorrection: true, captureWorldEvidence: true, coarseMotion: localCoarseMotion,
            recentJump: recentJump);
        lostTracking |= tracked.RequiresWorldRecovery;
        var atlasWriteAllowed = false;
        if (admitted.AllowsAtlasWrite && tracked.AllowsAtlasWrite && tracked.RoomAllowsAtlasWrite)
        {
            if (lostTracking) world.NotifyTrackingLoss((ulong)captureGeneration);
            lostTracking = false;
            var request = WindowsLiveWorldFrame.FromTracking(frame, masks, prepared, tracked, signal,
                (frame.ObservedAt - DateTimeOffset.UnixEpoch).TotalSeconds, timestamp, (ulong)captureGeneration, raster);
            var result = world.Process(request, raster);
            atlasWriteAllowed = result.AllowsAtlasComposition;
            if (result.State == WindowsLiveWorldPipelineState.Failed) throw new IOException(result.Diagnostic);
            if (!result.Discarded) publication = (request, result);
            if (result.AllowsAtlasWrite)
            {
                if (result.RebuiltAtlas is { } rebuilt) raster = rebuilt;
                Map = UpdateMap(replace: result.RebuiltAtlas is not null);
            }
        }

        var scope = new WindowsLiveWorldFrameScope((ulong)captureGeneration, tracked.RoomId, timestamp,
            tracked.WalkedCoordinateEpoch, tracked.MeasuredLineage, tracked.WalkedGroundLineage, tracked.RequiresWorldRecovery);
        var usePlacement = measureReplay || admitted.AdmitsTracking && tracked.RoomAllowsAtlasWrite;
        var placement = usePlacement && publication is { } latest ? latest.Result.ProjectFrame(latest.Frame, scope) : null;
        GameplayPathView? paths = null;
        if (admitted.AdmitsTracking && tracked.RoomAllowsAtlasWrite)
        {
            if (publication is { } placed && placement is { IsPlaced: true } anchor
                && placed.Result.RegisteredPath(tracked.WalkedCoordinateEpoch) is { } registration
                && (tracked.Observation.GroundVerified ? tracked.Ground.CameraPosition : tracked.MeasuredSceneryCamera) is { } local)
            {
                var camera = new AtlasPoint(local.X + anchor.WorldFromLocal.X, local.Y + anchor.WorldFromLocal.Y);
                paths = tracking.Paths.Observe(new(tracked.RoomId, timestamp, frame.Width, frame.Height,
                    camera, registration.Room.Ground, prepared.Terrain?.Floors ?? [], tracked.Terrain,
                    tracked.Contact.MeasuredFoot, prepared.ContactKnight ?? masks.GroundKnight, tracked.Contact.Wall)
                {
                    Atlas = registration with { WorldFromLocal = anchor.WorldFromLocal },
                    CaptureGeneration = captureGeneration
                });
            }
            else tracking.Paths.Suspend();
        }
        else tracking.Paths.Suspend();
        var message = !admitted.AdmitsTracking ? recognized is { IsGameplay: false } ? recognized.DisplayText : "Waiting for visible gameplay"
            : tracked.Observation.GroundVerified ? "Ground tracked" : "Waiting for measured ground";
        var review = admitted.AdmitsTracking && tracked.RoomAllowsAtlasWrite
            ? new GameplayGroundFrame(frame, captureGeneration, tracked.RoomId, tracked.WalkedCoordinateEpoch,
                tracked.Observation.Source, tracked.Ground)
            : null;
        var telemetry = tracked.Observation.Telemetry;
        var offset = placement?.WorldFromLocal ?? default;
        return new(message, Map, paths)
        {
            GroundFrame = review,
            ReplayObservation = measureReplay
                ? new(new(telemetry.CameraX + offset.X, telemetry.CameraY + offset.Y), admitted.AdmitsTracking,
                    tracked.Observation.GroundVerified, placement?.IsPlaced == true && Map.PlacedFrames > 0,
                    masks, recentJump, tracked, signal, WindowsLiveWorldPipeline.RoomIdentifier(tracked.RoomId),
                    (ulong)Math.Max(0, publication?.Result.Revision ?? 0), camera.PlacementRecoveryState, atlasWriteAllowed)
                : null
        };
    }

    public GameplayPathView? SelectObjective(GameplayPathView view, AtlasPoint point, double tolerance) =>
        tracking.Paths.SelectObjective(view, point, tolerance);

    private GameplayAtlasMap UpdateMap(bool replace)
    {
        if (replace)
        {
            tiles.Clear();
            rasterRevision = -1;
        }
        var value = raster.SnapshotSince(rasterRevision);
        rasterRevision = value.Revision;
        foreach (var tile in value.Tiles) tiles[tile.Coordinate] = tile;
        return new(raster.TileSize, tiles.Values.ToArray(), world.SavedWorld, raster.AcceptedFrameCount);
    }

    public static GameplayAtlasCapture Rebuild(string inputPath, string worldDirectory, string supportRoot,
        Func<BgraFrame, IReadOnlyList<ObjectDetection>> detect, CancellationToken cancellationToken)
    {
        inputPath = Path.GetFullPath(inputPath);
        var recording = new RecordedInputPathStore().Load(inputPath);
        var summary = recording.VisualFrameArchive ?? throw new InvalidDataException("The input path has no saved frames.");
        var reader = new VisualReplayArchiveReader(Path.GetDirectoryName(inputPath)!, summary, recording.Id, requireComplete: false);
        var inputs = new Dictionary<(ulong Generation, double Time), VisualReplayGroundInput>();
        foreach (var input in reader.Manifest.GroundInputs)
        {
            if (input is null || !double.IsFinite(input.CaptureTimestamp))
                throw new InvalidDataException("The recording contains invalid ground-mask timing.");
            inputs[(input.CaptureGeneration, input.CaptureTimestamp)] = input;
        }
        var started = reader.Manifest.StageEvents.Where(item => item.Stage == "visionStarted")
            .Select(item => (item.CaptureGeneration, item.CaptureTimestamp)).ToHashSet();
        var start = reader.Manifest.Configuration.TryGetValue("inputStartedAt", out var startText)
            && double.TryParse(startText, System.Globalization.CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) ? value : reader.Manifest.Frames.FirstOrDefault()?.CapturedAt ?? 0;
        var result = new GameplayAtlasCapture(worldDirectory, supportRoot, detect);
        var eventIndex = 0;
        var held = InputButtons.None;
        foreach (var evidence in reader.Manifest.Frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (evidence.CaptureGeneration, evidence.CaptureTimestamp);
            if (evidence.FileName is null || started.Count > 0 && !started.Contains(key)) continue;
            var offset = evidence.CapturedAt - start;
            while (eventIndex < recording.Events.Count && recording.Events[eventIndex].Offset <= offset)
            {
                var entry = recording.Events[eventIndex++];
                var button = entry.Button.ToInputButton();
                held = entry.Transition == RecordedInputTransition.Pressed ? held | button : held & ~button;
            }
            var image = reader.ReadImage(evidence);
            var frame = new BgraFrame(image.Width, image.Height, image.Stride, image.Pixels, image.CaptureId,
                recording.CreatedAt.AddSeconds(offset));
            inputs.TryGetValue(key, out var input);
            result.Observe(frame, evidence.CaptureTimestamp, checked((long)evidence.CaptureGeneration),
                input?.WindowsMovementButtons ?? held, input);
        }
        if (result.Map.Tiles.Count == 0)
            throw new InvalidDataException("The recording did not establish any measured Gameplay Atlas placement.");
        return result;
    }

    public static string CopyWorld(string source, string destination, CancellationToken cancellationToken = default)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        _ = LiveWorldSessionStore.ValidateExisting(source);
        var parent = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("Choose a new world directory.");
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, $".world-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(staging, "frames"));
            foreach (var name in new[] { "manifest.json", "scene.snapshot", "visual-rooms.json", SaveProfileAtlas.Filename })
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(source, name);
                if (File.Exists(path)) CopyFile(path, Path.Combine(staging, name));
            }
            foreach (var file in Directory.EnumerateFiles(Path.Combine(source, "frames"), "*.png"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                CopyFile(file, Path.Combine(staging, "frames", Path.GetFileName(file)));
            }
            _ = LiveWorldSessionStore.ValidateExisting(staging);
            _ = SaveProfileAtlas.Read(staging);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            return destination;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static void CopyFile(string from, string to)
        {
            if (new FileInfo(from).LinkTarget is not null)
                throw new InvalidDataException("A gameplay world cannot include linked evidence files.");
            File.Copy(from, to);
        }
    }
}
