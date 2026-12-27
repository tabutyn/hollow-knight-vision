namespace HollowKnightVision.Windows.Core;

/// <summary>Composes an Atlas from frame-matched captures, including saved recordings.</summary>
public sealed class HackerAtlasCapture
{
    private const double RasterInterval = .4;
    private readonly HackerFramePreparer preparer = new();
    private readonly HackerAtlasPipeline pipeline;
    private Guid? session;
    private string? lastScene;
    private double lastRasterTime = double.NegativeInfinity;
    private double lastCaptureTime = double.NegativeInfinity;
    private long lastUnityFrame = -1;

    public HackerAtlasCapture(HackerAtlasArchive? archive = null, HudStencilTemplate? hud = null)
    {
        pipeline = archive is null ? new() : HackerAtlasPipeline.FromArchive(archive);
        if (archive is not null) preparer.RestoreRoomAnchors(archive.Rooms);
        pipeline.ConfigureHudTemplate(hud);
    }

    public HackerAtlasOutput Snapshot() => pipeline.Snapshot();

    public void ConfigureHud(HudStencilTemplate? template) => pipeline.ConfigureHudTemplate(template);

    public HackerAtlasArchive Archive(IReadOnlyDictionary<string, AtlasPoint> offsets) =>
        pipeline.CaptureArchive(offsets).Archive;

    public HackerAtlasOutput? Append(HackerMatchedFrame match)
    {
        var frame = match.Capture;
        var sample = match.Sample;
        if (frame.UnityFrame != HackerFrameSynchronizer.Key(sample.UnityFrame)
            || !double.IsFinite(frame.CapturedAt) || !sample.HasFiniteCoordinates()
            || string.IsNullOrWhiteSpace(sample.SceneName))
            return null;
        if (session != sample.SessionId)
        {
            if (session.HasValue)
            {
                preparer.RestoreRoomAnchors(Archive(new Dictionary<string, AtlasPoint>()).Rooms);
                pipeline.EndCaptureSession();
            }
            session = sample.SessionId;
            lastScene = null;
            lastCaptureTime = lastRasterTime = double.NegativeInfinity;
            lastUnityFrame = -1;
        }
        if (frame.CapturedAt <= lastCaptureTime || sample.UnityFrame <= lastUnityFrame) return null;
        if (double.IsFinite(lastCaptureTime) && frame.CapturedAt - lastCaptureTime > 2)
        {
            preparer.RestoreRoomAnchors(Archive(new Dictionary<string, AtlasPoint>()).Rooms);
            pipeline.EndCaptureSession();
            lastScene = null;
        }
        lastCaptureTime = frame.CapturedAt;
        lastUnityFrame = sample.UnityFrame;

        var integrate = sample.SceneName != lastScene || frame.CapturedAt - lastRasterTime >= RasterInterval;
        if (preparer.Process(match with { Capture = frame with { IntegratesAtlas = integrate } }) is not { } prepared)
            return null;
        var registrations = pipeline.SaveSummary.RegistrationCount;
        var output = pipeline.Process(prepared);
        if (pipeline.SaveSummary.RegistrationCount != registrations)
        {
            lastRasterTime = frame.CapturedAt;
            lastScene = output?.SceneName ?? prepared.SceneName;
        }
        return output;
    }

    public static HackerAtlasCapture Rebuild(string inputPath, HudStencilTemplate? hud = null,
        CancellationToken cancellationToken = default)
    {
        inputPath = Path.GetFullPath(inputPath);
        var recording = new RecordedInputPathStore().Load(inputPath);
        var archive = recording.VisualFrameArchive ?? throw new InvalidDataException("This input path has no frame archive.");
        var reader = new VisualReplayArchiveReader(Path.GetDirectoryName(inputPath)!, archive, recording.Id,
            requireComplete: false);
        var samples = new Dictionary<int, RecordedGroundTruthSample>();
        foreach (var rows in recording.GroundTruthTrace.Where(row => row.Sample.CameraAvailable)
                     .GroupBy(row => HackerFrameSynchronizer.Key(row.Sample.UnityFrame)))
        {
            var first = rows.First();
            var payload = ReceiverWireCodec.EncodeLine(first.Sample);
            if (rows.Skip(1).All(row => ReceiverWireCodec.EncodeLine(row.Sample) == payload))
                samples.Add(rows.Key, first);
        }
        var result = new HackerAtlasCapture(hud: hud);
        foreach (var frame in reader.Manifest.Frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.FileName is null || frame.RenderedGameFrame is not { } marker
                || !samples.TryGetValue(marker, out var sample)) continue;
            var image = reader.ReadImage(frame);
            if (RenderedFrameMarker.Decode(image) != marker) continue;
            result.Append(new(new(marker, image, frame.CaptureTimestamp, IntegratesAtlas: true),
                sample.Sample, sample.ReceivedTimestamp));
        }
        if (result.pipeline.SaveSummary.RegistrationCount == 0)
            throw new InvalidDataException("No frames in this recording matched usable Hacker camera telemetry.");
        return result;
    }
}
