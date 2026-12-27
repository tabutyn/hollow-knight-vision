using System.Threading.Channels;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal sealed class LiveReplayEvaluation
{
    internal const string LibraryDirectoryName = "replay-atlases-v1";

    internal sealed record FirstDivergence(double Offset, int Frame, PlaybackDivergenceDecision Decision);
    internal sealed record Result(string Mode, string Status, bool Completed, string? Failure,
        int MatchedSamples, int EvaluatedSamples, double MaximumErrorPixels, FirstDivergence? Divergence);

    private sealed record Frame(Pass Pass, DesktopCaptureSample Sample, double Timestamp, ulong Generation,
        InputButtons? Movement, int? Marker);
    private sealed record ReadinessEvidence(double Timestamp, bool GroundVerified, bool WorldReady);
    private sealed class Pass(GameplayAtlasCapture map, double startedAt)
    {
        internal GameplayAtlasCapture Map { get; } = map;
        internal double StartedAt { get; } = startedAt;
        internal ReadinessEvidence? Latest;
    }

    private readonly WindowsGameControlForwarder receiver;
    private readonly DesktopCaptureTarget target;
    private readonly PlaybackFrameSize frameSize;
    private readonly bool failFast;
    private readonly CancellationTokenSource playback;
    private readonly object evidenceLock = new();
    private readonly PlaybackDivergenceMonitor monitor = new();
    private readonly Channel<Frame> frames = Channel.CreateBounded<Frame>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task processing;
    private Pass? current;
    private BgraFrame? offered;
    private double? evaluationStart;
    private FirstDivergence? divergence;
    private Exception? failure;

    internal LiveReplayEvaluation(WindowsGameControlForwarder receiver, DesktopCaptureSample sample,
        bool failFast, CancellationTokenSource playback)
    {
        this.receiver = receiver;
        target = sample.Target;
        frameSize = new(sample.Frame.Width, sample.Frame.Height);
        this.failFast = failFast;
        this.playback = playback;
        processing = Task.Run(ProcessAsync);
    }

    internal string Mode => failFast ? "fail-fast" : "full-trace";

    internal void UseWorld(GameplayAtlasCapture map, double after) => Volatile.Write(ref current, new Pass(map, after));

    internal async Task WaitUntilReadyAsync(RecordedGameCheckpoint checkpoint, Action<string> waiting, CancellationToken token)
    {
        var pass = Volatile.Read(ref current) ?? throw new InvalidOperationException("No replay world is active.");
        var readiness = new ReplayReadiness();
        var deadline = MainWindow.ControlClock() + 30;
        while (MainWindow.ControlClock() < deadline)
        {
            token.ThrowIfCancellationRequested();
            var evidence = Volatile.Read(ref pass.Latest);
            var truth = receiver.TryGetFreshGroundTruth(TimeSpan.FromMilliseconds(500), out var sample) ? sample : null;
            if (readiness.Observe(checkpoint, truth, MainWindow.ControlClock(), evidence?.Timestamp ?? 0,
                evidence?.GroundVerified == true, evidence?.WorldReady == true)) return;
            waiting(readiness.WaitingFor);
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        throw new TimeoutException($"Replay preparation timed out waiting for {readiness.WaitingFor}.");
    }

    internal void Begin(double timestamp)
    {
        lock (evidenceLock)
        {
            monitor.Prepare();
            monitor.BeginEvaluation(timestamp);
            evaluationStart = timestamp;
        }
    }

    internal void Offer(DesktopCaptureSample sample, double timestamp, ulong generation, InputButtons? movement, int? marker)
    {
        if (ReferenceEquals(offered, sample.Frame) || Volatile.Read(ref current) is not { } pass || timestamp < pass.StartedAt) return;
        if (sample.Target != target || sample.Frame.Width != frameSize.Width || sample.Frame.Height != frameSize.Height)
        {
            Fail(new IOException("The game capture target or frame size changed during replay."));
            return;
        }
        offered = sample.Frame;
        frames.Writer.TryWrite(new(pass, sample, timestamp, generation, movement, marker));
    }

    internal void ObserveTruth(ReceiverGroundTruthSample sample, double timestamp)
    {
        lock (evidenceLock)
        {
            if (evaluationStart is { } start && timestamp >= start)
                Remember(monitor.AppendGroundTruth(sample, timestamp, frameSize), timestamp - start,
                    ConnectedGroundTruthCameraTracker.FrameKey(sample.UnityFrame));
        }
    }

    private async Task ProcessAsync()
    {
        try
        {
            await foreach (var frame in frames.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (!ReferenceEquals(frame.Pass, Volatile.Read(ref current))) continue;
                var image = frame.Sample.Frame;
                var reading = frame.Pass.Map.Observe(image, frame.Timestamp, checked((long)frame.Generation),
                    frame.Movement, measureReplay: true);
                if (reading.ReplayObservation is not { } observation) continue;
                Volatile.Write(ref frame.Pass.Latest, new(frame.Timestamp, observation.GroundVerified, observation.WorldReady));
                lock (evidenceLock)
                {
                    if (evaluationStart is not { } start || frame.Timestamp < start) continue;
                    receiver.RecordVisualStage("visionStarted", frame.Timestamp, frame.Generation);
                    receiver.RecordVisualGroundInput(frame.Timestamp, frame.Generation, image.Height,
                        observation.Masks, frame.Movement, observation.RecentJump);
                    var tracking = observation.Tracking;
                    var visual = tracking.Observation;
                    receiver.RecordVisualTracking(frame.Timestamp, InputPathTrackingObservation.FromGround(tracking.Ground),
                        observation.Camera, visual.Source, visual.MotionBridgeConfidence,
                        tracking.MotionBridgeActive ? visual.Source : null, observation.Signal.MeanPeak,
                        observation.Signal.VisibleFraction, frame.Marker, observation.AtlasWriteAllowed,
                        tracking.CameraMilliseconds, observation.RoomId, observation.RoomRevision, observation.RecoveryState,
                        visual.FloorlessEvidence, visual.SceneMotionMilliseconds, visual.RecoveredAtlasReferenceTimestamp);
                    receiver.RecordVisualStage("visionFinished", frame.Timestamp, frame.Generation);
                    if (frame.Marker is { } key && double.IsFinite(observation.Camera.X) && double.IsFinite(observation.Camera.Y))
                        Remember(monitor.AppendVision(key, observation.Camera, frame.Timestamp, !observation.Admitted),
                            frame.Timestamp - start, key);
                }
            }
        }
        catch (Exception error) { Fail(error); }
    }

    private void Remember(PlaybackDivergenceDecision? decision, double offset, int frame)
    {
        if (decision is null || divergence is not null) return;
        divergence = new(offset, frame, decision);
        if (failFast) playback.Cancel();
    }

    private void Fail(Exception error)
    {
        if (Interlocked.CompareExchange(ref failure, error, null) is not null) return;
        playback.Cancel();
    }

    internal async Task<Result> CompleteAsync(bool completed, string? error)
    {
        frames.Writer.TryComplete();
        await processing.ConfigureAwait(false);
        lock (evidenceLock)
        {
            evaluationStart = null;
            var reason = failure?.Message ?? error;
            var status = divergence is not null ? "diverged" : !completed || reason is not null ? "incomplete"
                : monitor.EvaluatedSampleCount < PlaybackDivergenceMonitor.RequiredConsecutiveSamples
                    ? "insufficient-evidence" : "no-sustained-divergence";
            var result = new Result(Mode, status, completed, reason, monitor.MatchedSampleCount,
                monitor.EvaluatedSampleCount, monitor.MaximumErrorPixels, divergence);
            monitor.Stop();
            return result;
        }
    }
}
