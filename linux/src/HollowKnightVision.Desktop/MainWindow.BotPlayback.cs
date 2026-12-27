using System.Diagnostics;
using Avalonia.Interactivity;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed record PlaybackObservation(BotPlaybackUpdate? Update, BotCaptureObservation? Row,
        InputButtons Previous, string? Scene, string? StopReason = null);

    private sealed record WaypointTarget(AtlasWaypoint Point, Guid ReceiverSession);

    private sealed class LiveBotRun(WindowsGameControlForwarder receiver, Guid owner, BotCaptureDomain domain,
        DesktopCaptureTarget target, long generation)
    {
        internal WindowsGameControlForwarder Receiver { get; } = receiver;
        internal Guid Owner { get; } = owner;
        internal BotCaptureDomain Domain { get; } = domain;
        internal DesktopCaptureTarget Target { get; } = target;
        internal long Generation { get; } = generation;
        internal WaypointTarget? Waypoint { get; init; }
        internal double StartedAt { get; init; }
        internal FreshBotStartup? Startup { get; set; }
        internal DesktopBotPolicy? Policy { get; set; }
        internal BotEvaluationRecorder? Evaluation { get; set; }
        internal Task<PlaybackObservation>? Pending { get; set; }
        internal bool WaitingForAtlasProfile { get; set; }
        internal Task? HackerAudit { get; set; }
        internal BotPlaybackUpdate Update { get; set; } = new("Loading bot policy…");
        internal long LastFrame { get; set; }
        internal int Decisions { get; set; }
        internal BotCaptureObservation? LastDecisionObservation { get; set; }

        internal void RecordInput(Guid owner, InputButtons buttons, double timestamp)
        {
            if (owner == Owner) Evaluation?.RecordControls(buttons, timestamp);
        }
    }

    private sealed class DesktopBotPolicy(
        BotCaptureDomain domain, BotPolicyPlayback? playback, BotHackerVisit route,
        Func<BgraFrame, AutoNavigationRunner.StartupStencilEvidence> stencils,
        Func<BgraFrame, IReadOnlyList<ObjectDetection>> detect,
        AtlasWaypoint? waypoint = null, BotWaypointPlayback? seek = null)
    {
        private readonly BotVisualGymObservationSource? visual = domain == BotCaptureDomain.Gameplay ? new() : null;
        private readonly Dictionary<string, int> rooms = new(StringComparer.Ordinal);

        internal bool WantsObservation(double timestamp) => seek?.WantsObservation(timestamp) ?? playback!.WantsObservation(timestamp);

        internal PlaybackObservation Observe(BgraFrame frame, double timestamp, HackerMatchedFrame? match, InputButtons previous,
            long generation, HackerAtlasObjectives objectives, HackerAtlasRoom? registeredRoom, BotEvaluationRecorder evaluation)
        {
            var exact = match is not null
                ? ObserveHacker(match, timestamp, generation, previous, objectives, registeredRoom) : null;
            BotVisualGymReading? observed = null;
            var row = exact;
            if (visual is not null)
            {
                var stencil = stencils(frame);
                observed = visual.Observe(frame, timestamp, previous, detect, stencil.Hud, stencil.Menu,
                    ControlClock, auditGeneration: (ulong)generation);
                row = observed.Observation is { } reading
                    ? (reading with { Generation = generation }).WithSharedHackerPath(exact) : null;
            }

            var scene = match?.Sample.SceneName;
            var timing = new BotCaptureTiming(timestamp, row?.AvailableAt ?? ControlClock(), generation, row?.RoomId ?? 0, 0);
            evaluation.RecordFrame(frame, timing, row, scene, observed?.Observation?.DetectedTerrain?.Floors ?? [],
                visual is null || observed?.GroundInput is not null ? exact?.AuthoredTerrain : null, observed?.GroundInput,
                match?.Capture.UnityFrame ?? RenderedFrameMarker.Decode(frame), awaitHackerVisual: visual is null);
            var now = ControlClock();
            if (seek is null) return new(playback!.Evaluate(row, previous, now), row, previous, scene);
            var (update, reason) = seek.Evaluate(row, match, route, previous, now);
            return new(update, row, previous, scene, reason);
        }

        internal void RecordHackerAudit(HackerMatchedFrame match, long generation, InputButtons previous,
            BotEvaluationRecorder evaluation)
        {
            var frame = match.Capture.Image;
            var masks = GameplaySceneMasks.Create(frame, detect(frame), stencils(frame).Hud);
            var ground = GameplayTerrainAnalysis.Analyze(frame, masks);
            var terrain = TerrainWallDetector.Detect(ground.Edges, ground.Floors);
            var input = VisualReplayGroundInput.FromTracking(match.Capture.CapturedAt, (ulong)generation, frame.Height,
                masks, previous);
            evaluation.RecordHackerVisualEvidence(input, BotObservationBuilder.ProjectDetectedFloors(frame,
                ground.Floors, terrain.Walls, masks: masks));
        }

        private BotCaptureObservation? ObserveHacker(HackerMatchedFrame match, double timestamp, long generation, InputButtons previous,
            HackerAtlasObjectives objectives, HackerAtlasRoom? registeredRoom)
        {
            var sample = match.Sample;
            if (string.IsNullOrWhiteSpace(sample.SceneName)) return null;
            if (!rooms.TryGetValue(sample.SceneName, out var room)) rooms[sample.SceneName] = room = rooms.Count + 1;
            var size = new WorldSize(match.Capture.Image.Width, match.Capture.Image.Height);
            return route.Observe(size, match.Capture.UnityFrame, sample, new(timestamp, ControlClock(), generation, room, 0),
                match.Capture.MovementButtons ?? previous, revision: 0, objective: waypoint?.Objective ?? objectives.SelectedFor(sample.SceneName),
                automaticObjective: waypoint is null && objectives.IsAutomatic(sample.SceneName), registeredRoom: registeredRoom);
        }
    }

    private readonly HackerFrameSynchronizer controlFrames = new();
    private HackerMatchedFrame? latestMatched;
    private LiveBotRun? botRun;

    internal static double ControlClock() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void ReceiveControlTelemetry(ReceiverGroundTruthSample sample, double timestamp)
    {
        Volatile.Read(ref replayEvaluation)?.ObserveTruth(sample, timestamp);
        if (controlFrames.Append(sample, timestamp) is { } match)
            PublishMatchedFrame(match);
    }

    private void PublishMatchedFrame(HackerMatchedFrame match)
    {
        Volatile.Read(ref stepCapture)?.Observe(match);
        // Capture and telemetry can finish the join on separate threads.
        var previous = Volatile.Read(ref latestMatched);
        while (previous is null || match.Capture.CapturedAt > previous.Capture.CapturedAt)
        {
            var current = Interlocked.CompareExchange(ref latestMatched, match, previous);
            if (ReferenceEquals(current, previous)) return;
            previous = current;
        }
    }

    private async void ToggleBotPlayback(object? sender, RoutedEventArgs args)
    {
        if (botRun is not null)
        {
            StopBotPlayback("Bot stopped.", "user-stop");
            return;
        }
        if (!CanStartBotPlayback || preparingFreshBotTrial || gameControls is not { } active
            || capture.Sample is not { } sample) return;
        var domain = BotDomain.SelectedIndex == 1 ? BotCaptureDomain.Hacker : BotCaptureDomain.Gameplay;
        await StartBotPlaybackAsync(active, sample.Target, domain);
    }

    private async Task StartBotPlaybackAsync(WindowsGameControlForwarder active, DesktopCaptureTarget target,
        BotCaptureDomain domain, FreshBotStartup? startup = null, WaypointTarget? waypoint = null)
    {
        if (startup is not null && (!await RestoreFocusAfterTrialConfirmationAsync() || !CanStartBotPlayback
            || !ReferenceEquals(gameControls, active) || capture.Sample?.Target != target || botRun is not null))
        {
            if (!closed) SetStatus("Focus Vision in Controls with the same game before starting the fresh trial.");
            return;
        }
        DisarmThinkingControl("Bot playback took over.");
        ReleaseManualControls();
        if (active.BeginBotControl() is not { } owner)
        {
            SetStatus("Connect an idle receiver before starting the bot.");
            return;
        }
        var startedAt = ControlClock();
        var run = new LiveBotRun(active, owner, domain, target, (long)controlCaptureGeneration)
            { Startup = startup, Waypoint = waypoint, StartedAt = startedAt };
        botRun = run;
        if (waypoint is null) Viewport.Focus();
        try
        {
            var loaded = await Task.Run(() => LoadBotPolicy(domain, waypoint?.Point));
            if (!ReferenceEquals(run, botRun)) return;
            var evaluation = new BotEvaluationRecorder(BotEvaluationRoot, domain, loaded.Name, loaded.ModelHash,
                loaded.Ground, run.Generation, startedAt, prepareImmediately: true, waypoint: waypoint?.Point);
            run.Evaluation = evaluation;
            await evaluation.Preparation;
            if (!ReferenceEquals(run, botRun)) return;
            if (startup is null) run.Receiver.BotInputSent += run.RecordInput;
            run.Policy = loaded.Policy;
            run.Update = new(startup?.Session.Status ?? BotPlaybackUpdate.WaitingForFrame);
            SetStatus($"{(domain == BotCaptureDomain.Hacker ? "Hacker" : "Gameplay")} · {loaded.Name}");
        }
        catch (Exception error)
        {
            if (ReferenceEquals(run, botRun)) StopBotPlayback(error.Message, "playback-start-failed");
        }
    }

    private (DesktopBotPolicy Policy, string Name, string? ModelHash, GroundTruthLineDocument Ground) LoadBotPolicy(
        BotCaptureDomain domain, AtlasWaypoint? waypoint)
    {
        var labels = new GroundTruthLineStore(Path.Combine(options.SupportRoot, GroundTruthLineStore.Filename)).Load();
        var links = new AtlasPathLinkStore(Path.Combine(options.SupportRoot, AtlasPathLinkStore.Filename));
        if (links.Issue is { } issue) throw new InvalidDataException(issue);
        if (domain == BotCaptureDomain.Hacker && !labels.AuthoredLines.Any())
            throw new InvalidOperationException($"Hacker playback needs authored ground in {GroundTruthLineStore.Filename}.");

        var stencils = AutoNavigationRunner.CreateGymStencilSource(options.SupportRoot);
        var route = new BotHackerVisit(labels, links, includeThinkingRoutes: waypoint is not null);
        if (waypoint is not null)
        {
            var actor = BotTraverseActor.Load("bundled", (ulong)Stopwatch.GetTimestamp());
            return (new DesktopBotPolicy(domain, null, route, stencils, frame => Detect(frame, 0).Detections,
                waypoint, new(waypoint, actor)), "Traverse batch 202", actor.SourceCheckpointSha256, labels);
        }
        var selected = new BotModelStore(BotRoot, domain).LoadPlayback();
        var policy = selected is null
            ? new BotPolicyPlayback(BotStarterPolicy.Load(layoutPath: Path.Combine(packageRoot, "training", "playing-policy-inputs.json")), domain)
            : new BotPolicyPlayback(selected.Policy, domain);
        return (new DesktopBotPolicy(domain, policy, route, stencils,
            frame => Detect(frame, 0).Detections), selected?.Policy.Name ?? "Built-in playing policy",
            selected?.Policy.SourceCheckpointSha256, labels);
    }

    private void RefreshBotPlayback(BgraFrame? image, WindowsGameControlForwarder? active)
    {
        var run = botRun;
        if (workspace == Workspace.Controls)
        {
            BotButton.Content = run is null ? "Play bot" : "Stop bot";
            BotButton.IsEnabled = run is not null || CanStartBotPlayback && !preparingFreshBotTrial;
            FreshBotTrialButton.IsEnabled = run is null && CanStartBotPlayback && !preparingFreshBotTrial;
            BotDomain.IsEnabled = run is null && !preparingFreshBotTrial;
            BotStatus.IsVisible = run is not null;
            BotStatus.Text = run?.Update.StatusAt(ControlClock());
        }
        if (run is null) return;
        if (image is null || active is null || !ReferenceEquals(run.Receiver, active) || !active.OwnsBotControl(run.Owner)
            || capture.Sample is not { NativeInput: null } sample || sample.Target != run.Target
            || (long)controlCaptureGeneration != run.Generation)
        {
            StopBotPlayback("Bot stopped after the game or receiver became unavailable.");
            return;
        }
        if (run.Waypoint is { } destination && (workspace != Workspace.Atlas || !IsActive
            || !active.TryGetFreshGroundTruth(TimeSpan.FromSeconds(.5), out var ground)
            || ground.SessionId != destination.ReceiverSession || ground.AtlasGameplayActive != true
            || ground.SceneName != destination.Point.Scene))
        {
            StopBotPlayback("Waypoint seek stopped after losing the game, room, or receiver.", "waypoint-interrupted");
            return;
        }
        if (run.Policy is not { } policy || run.Evaluation is not { } evaluation) return;
        if (run.Startup is { } startup)
        {
            if (!AdvanceFreshBotTrial(run, startup, image)) return;
            run.Startup = null;
        }
        if (ProfileAtlasHeld)
        {
            run.WaitingForAtlasProfile = true;
            active.NeutralizeBotControl(run.Owner);
            run.Update = new("Waiting for the Atlas for this playthrough…");
            return;
        }
        if (run.WaitingForAtlasProfile)
        {
            // Wait for the observation worker before resuming its stateful policy,
            // and discard any decision made against the previous playthrough.
            if (run.Pending is { IsCompleted: false }) return;
            _ = run.Pending?.Exception;
            run.Pending = null;
            run.WaitingForAtlasProfile = false;
        }
        if (run.Pending is { IsCompleted: true } completed)
        {
            run.Pending = null;
            if (!completed.IsCompletedSuccessfully)
            {
                StopBotPlayback(completed.Exception?.GetBaseException().Message ?? "Bot observation stopped.");
                return;
            }
            var observation = completed.Result;
            if (observation.StopReason is { } reason)
            {
                StopBotPlayback(observation.Update?.Status, reason);
                return;
            }
            if (observation.Update is { } update)
            {
                var queued = active.ApplyBotPlayback(run.Owner, update);
                if (update.Decision is { } decision && observation.Row is { } row)
                {
                    evaluation.RecordDecision(row, decision.Action.Buttons, observation.Previous, observation.Scene, queued);
                    if (queued)
                    {
                        run.Decisions++;
                        run.LastDecisionObservation = row;
                    }
                }
                if (!queued)
                {
                    active.NeutralizeBotControl(run.Owner);
                    update = new(BotPlaybackUpdate.WaitingForFrame);
                }
                run.Update = update;
            }
        }
        if (run.Pending is not null) return;

        var match = Volatile.Read(ref latestMatched);
        var frame = run.Domain == BotCaptureDomain.Hacker ? match?.Capture.Image : image;
        if (frame is null || frame.CaptureId <= run.LastFrame || FrameTimestamp(frame) is not { } capturedAt) return;
        var exact = match is { Sample.AtlasGameplayActive: true } && match.Capture.Image.CaptureId == frame.CaptureId
            ? match : null;
        var timestamp = exact?.Capture.CapturedAt ?? capturedAt;
        if (run.Waypoint is not null && timestamp < run.StartedAt) return;
        if (!policy.WantsObservation(timestamp)) return;
        run.LastFrame = frame.CaptureId;
        var previous = exact?.Capture.MovementButtons ?? active.CaptureMovement() ?? InputButtons.None;
        var objectives = Volatile.Read(ref atlasObjectives);
        var registeredRoom = exact is null ? null : Volatile.Read(ref atlasSnapshot)?.Rooms
            .FirstOrDefault(room => room.SceneName == exact.Sample.SceneName);
        run.Pending = Task.Run(() =>
            policy.Observe(frame, timestamp, exact, previous, run.Generation, objectives, registeredRoom, evaluation));
        if (run.Domain == BotCaptureDomain.Hacker && exact is not null && run.HackerAudit is not { IsCompleted: false })
        {
            // Audit the exact receiver frame without making the policy wait for visual inference.
            var audit = run.HackerAudit = Task.Run(() => policy.RecordHackerAudit(exact, run.Generation, previous, evaluation));
            _ = ObserveBotCompletionAsync(audit);
        }
    }

    private void StopBotPlayback(string? message = null, string reason = "interrupted")
    {
        if (botRun is not { } run) return;
        botRun = null;
        run.Receiver.BotInputSent -= run.RecordInput;
        run.Receiver.EndBotControl(run.Owner);
        if (run.Pending is { } pending)
            _ = ObserveBotCompletionAsync(pending);
        if (message is not null) SetStatus(message);
        if (run.Evaluation is { } evaluation) FinishBotEvaluation(evaluation, ControlClock(), reason);
    }

    private static async Task ObserveBotCompletionAsync(Task pending)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception) { /* An obsolete observation cannot control the game. */ }
    }
}
