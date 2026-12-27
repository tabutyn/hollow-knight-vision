using System.Diagnostics;
using System.Threading.Channels;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal sealed class TrackingStepCapture(int segment, int frameCount,
    Func<BgraFrame, AutoNavigationRunner.StartupStencilEvidence> stencils,
    Func<BgraFrame, IReadOnlyList<ObjectDetection>> detect)
{
    private readonly Channel<HackerMatchedFrame> captures = Channel.CreateBounded<HackerMatchedFrame>(
        new BoundedChannelOptions(8) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly GameplayFrameAdmission admission = new();
    private readonly LiveGameStatusPipeline status = new(startsInGameplay: true);
    private readonly TrackingStepGate gate = new(segment, frameCount);
    private readonly List<TrackingControlledFrameTiming> timings = [];
    private TrackingStepProcessor processor = null!;
    private AtlasPoint alignment;

    public void Observe(HackerMatchedFrame match) => captures.Writer.TryWrite(match);

    public async Task<TrackingStepEvidence[]> SeedAsync(double restoredAt, CancellationToken token)
    {
        var matches = new List<TrackingStepEvidence>(20);
        var seen = new HashSet<long>();
        var latest = restoredAt;
        while (matches.Count < 20)
        {
            var match = await ReadAsync(sample => sample.Capture.CapturedAt > latest
                && sample.Sample.ControlledFrameId is null && seen.Add(sample.Sample.UnityFrame),
                "No matching game frames arrived while preparing the replay step.", token).ConfigureAwait(false);
            latest = match.Capture.CapturedAt;
            matches.Add(Evidence(match, match.Capture.CapturedAt));
        }
        var end = matches[^1].Input.Timestamp + 1.0 / 30;
        return matches.Select(value => value with { Input = value.Input with { Timestamp = value.Input.Timestamp - end } }).ToArray();
    }

    public void Ready(TrackingStepProcessor value, AtlasPoint offset) => (processor, alignment) = (value, offset);

    public async Task ScoreAsync(ControlledReplayFrame tick, ReceiverControlledFrameAcknowledgement ack, CancellationToken token)
    {
        var wait = Stopwatch.StartNew();
        var match = await ReadAsync(value => value.Sample.ControlledFrameId == ack.CommandId
            && value.Sample.UnityFrame >= ack.UnityFrame, "No matching rendered frame arrived for the controlled simulation tick.",
            token).ConfigureAwait(false);
        var evidence = Evidence(match, segment + tick.Offset);
        timings.Add(new(tick.Index, ack.CommandId, ack.UnityFrame, evidence.GameFrame, ack.DeltaSeconds,
            ack.GameWaitMilliseconds, wait.Elapsed.TotalMilliseconds));
        var started = Stopwatch.GetTimestamp();
        var result = processor.Process(evidence.Input);
        if (!gate.Observe(tick.Index, evidence, new(result.Telemetry.CameraX, result.Telemetry.CameraY), alignment,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds, result.Source, processor.LastProfile))
            throw new InvalidDataException(gate.Failure);
    }

    public TrackingStepAttempt Finish() => gate.Finish() with { ControlledFrames = timings.ToArray() };

    private async Task<HackerMatchedFrame> ReadAsync(Func<HackerMatchedFrame, bool> accept, string failure, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            while (true)
            {
                var candidate = await captures.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
                if (accept(candidate)) return candidate;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(failure); }
    }

    private TrackingStepEvidence Evidence(HackerMatchedFrame match, double timestamp)
    {
        var frame = match.Capture.Image;
        var transform = GroundTruthCameraTransform.FromSample(match.Sample, match.Capture.CapturedAt, new(frame.Width, frame.Height))
            ?? throw new InvalidDataException("The matching receiver frame has no valid camera projection.");
        var stencil = stencils(frame);
        var signal = FrameRegionRenderer.SignalProfile(frame);
        IReadOnlyList<ObjectDetection> detections = [];
        var recognized = status.Observe(stencil.Menu, stencil.Hud, match.Capture.CapturedAt,
            CreditsVisualSignature.IsLikelyCredits(frame), signal.HasGameplaySignal ? Infer : null).Status;
        var masks = GameplaySceneMasks.Create(frame, detections, stencil.Hud);
        var admitted = admission.Observe(signal, recognized?.IsGameplay == true, 0).AdmitsTracking;
        return new(new(frame, timestamp, match.Sample.SceneName, masks.GroundExclusions.ToArray(),
            masks.GroundRegions.OmittedRects.ToArray(), masks.GroundKnight, admitted)
        {
            MeasuredKnight = masks.ObservedPlayerBounds
        }, checked((int)match.Sample.UnityFrame), HackerAtlasCameraPlacement.CameraPosition(transform));

        IReadOnlyList<ObjectDetection> Infer() => detections = detect(frame);
    }
}
