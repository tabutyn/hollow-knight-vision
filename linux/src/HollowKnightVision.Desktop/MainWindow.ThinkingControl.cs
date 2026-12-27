using System.Text.Json;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private static readonly TimeSpan ThinkingReceiverAge = TimeSpan.FromSeconds(.5);

    private sealed class ThinkingControl(WindowsGameControlForwarder receiver, Guid owner, DesktopCaptureTarget target,
        ThinkingPlan plan, ThinkingManeuver maneuver, ThinkingAbilityDrive? drive, BotEvaluationRecorder recorder)
    {
        internal WindowsGameControlForwarder Receiver { get; } = receiver;
        internal Guid Owner { get; } = owner;
        internal DesktopCaptureTarget Target { get; } = target;
        internal ThinkingPlan Plan { get; } = plan;
        internal ThinkingManeuver Maneuver { get; } = maneuver;
        internal ThinkingAbilityDrive? Drive { get; } = drive;
        internal BotEvaluationRecorder Recorder { get; } = recorder;
        internal BotVisualGymObservationSource Visual { get; } = new();
        internal long LastEvaluationFrame { get; set; }
        internal ThinkingFrame? ObservationFrame { get; set; }
        internal Task<BotCaptureObservation?>? VisualObservation { get; set; }
        internal ThinkingFrame? ReadyFrame { get; set; }
        internal BotCaptureObservation? ReadyObservation { get; set; }
        internal string? Status { get; set; }

        internal void RecordInput(Guid owner, InputButtons buttons, double timestamp)
        {
            if (owner == Owner) Recorder.RecordControls(buttons, timestamp);
        }
    }

    private ThinkingControl? thinkingControl;
    private bool thinkingControlAllowed;
    private long thinkingControlPermission;

    private bool CanUseThinkingControls => !closed && workspace == Workspace.Controls
        && (IsActive || thinkingWindow?.IsActive == true) && thinkingWindow is not null
        && gameControls?.IsConnected == true && capture.Sample is { NativeInput: null }
        && !controlsChanging && !recordingChanging && !replayChanging && !transferringLibrary
        && !BotDemonstrationBusy && !playerOpsBusy && botRun is null && pressedGameKeys.Count == 0 && gamePointer is null;

    private void SetThinkingControl(bool allowed)
    {
        if (!allowed)
        {
            DisarmThinkingControl("Thinking control stopped.");
            return;
        }
        if (!CanUseThinkingControls) return;
        thinkingControlAllowed = true;
        thinkingControlPermission++;
        UpdateThinkingControlUi();
    }

    private void UpdateThinkingControlUi() =>
        thinkingWindow?.SetControl(CanUseThinkingControls && (thinkingControl is not null || gameControls?.CanBeginBotControl == true),
            thinkingControlAllowed, thinkingControl is not null);

    private void DisarmThinkingControl(string? status = null)
    {
        if (!thinkingControlAllowed && thinkingControl is null) return;
        thinkingControlAllowed = false;
        thinkingControlPermission++;
        StopThinkingControl(status ?? "Thinking controls unavailable.");
        UpdateThinkingControlUi();
    }

    private async Task StartThinkingControlAsync(ThinkingPlan plan, ThinkingCandidate offered, long permission, CancellationToken token)
    {
        if (offered.Action == ThinkingAction.MenuWait)
        {
            thinkingWindow?.SetStatus("Waiting for new menu evidence.");
            return;
        }
        if (!thinkingControlAllowed || thinkingControlPermission != permission || !CanUseThinkingControls
            || gameControls is not { } active || capture.Sample is not { } captured)
        {
            thinkingWindow?.SetStatus("Validated reply · game controls unavailable.");
            return;
        }
        var target = captured.Target;
        var currentProfile = gameTextReader.Profile;
        BotNativePolicy? motor = null;
        if (offered.UsesMovementActor)
        {
            motor = await Task.Run(() => new BotModelStore(BotRoot, plan.Scope.Domain).LoadPlayback()?.Policy, token);
            if (motor is null)
            {
                thinkingWindow?.SetStatus($"Select a verified {plan.Scope.Domain} movement checkpoint.");
                return;
            }
        }
        token.ThrowIfCancellationRequested();
        var now = ControlClock();
        if (!thinkingControlAllowed || thinkingControlPermission != permission || !CanUseThinkingControls
            || gameTextReader.Profile != currentProfile || !ReferenceEquals(gameControls, active)
            || capture.Sample?.Target != target || latestThinking is not { } current
            || plan.Pick(current.Sight, now) is not { } candidate || !ReceiverMatches(active, current.Sight))
        {
            thinkingWindow?.SetStatus("The offered target changed before controls were available.");
            return;
        }
        if (active.BeginBotControl() is not { } owner)
        {
            thinkingWindow?.SetStatus("Release the controls before starting an action.");
            return;
        }
        try
        {
            var evaluation = new BotEvaluationRecorder(BotEvaluationRoot, plan.Scope.Domain,
                motor?.Name ?? "Thinking", motor?.SourceCheckpointSha256, atlasGround.Document,
                plan.Scope.Generation, current.Sight.CapturedAt);
            var maneuver = new ThinkingManeuver(candidate, current.Sight, now);
            var lease = new ThinkingControl(active, owner, target, plan, maneuver,
                motor is null ? null : new(null, motor, candidate), evaluation);
            thinkingControl = lease;
            active.BotInputSent += lease.RecordInput;
            evaluation.RecordSkill(plan, candidate, plan.Scope.Context, "selected", now);
            UpdateThinkingControlUi();
            RefreshThinkingControl();
        }
        catch
        {
            if (thinkingControl is not null) StopThinkingControl("Could not start the Thinking action.");
            else active.EndBotControl(owner);
            throw;
        }
    }

    private static bool ReceiverMatches(WindowsGameControlForwarder receiver, ThinkingSight sight) =>
        sight.Scope.ReceiverSession is { } session && receiver.TryGetFreshGroundTruth(ThinkingReceiverAge, out var fresh)
        && fresh.SessionId == session;

    private void RefreshThinkingControl()
    {
        UpdateThinkingControlUi();
        if (thinkingControlAllowed && !CanUseThinkingControls)
        {
            DisarmThinkingControl("Game controls became unavailable.");
            return;
        }
        if (thinkingControl is not { } lease) return;
        var now = ControlClock();
        if (latestThinking is not { } frame || !ReferenceEquals(lease.Receiver, gameControls)
            || capture.Sample?.Target != lease.Target || !lease.Receiver.OwnsBotControl(lease.Owner)
            || !ReceiverMatches(lease.Receiver, frame.Sight) || !frame.Sight.IsFresh(now))
        {
            DisarmThinkingControl("Lost fresh game or receiver evidence.");
            return;
        }
        try
        {
            var previous = lease.Receiver.CaptureMovement();
            var passage = gameTextReader.LatestReading?.SatisfiedInspection == lease.Maneuver.StartedAt;
            var motion = lease.Maneuver.Step(frame.Sight, now, previous ?? InputButtons.None, passage, frame.Sight.Blocked ? 1 : 0);
            var (observed, row) = GetThinkingObservation(lease, frame, previous, now);
            RecordThinkingFrame(lease, observed, row, now);
            if (motion.Finished)
            {
                if (lease.Maneuver.Candidate is { Action: ThinkingAction.MenuMore, MenuPage: { } page }
                    && motion.Status.StartsWith("Menu advanced", StringComparison.Ordinal))
                    browsedThinkingMenus.Add(page.Key);
                StopThinkingControl(motion.Status, reportOutcome: true);
                return;
            }
            var buttons = lease.Drive?.Apply(motion, observed.Sight, row, previous, now, lease.Receiver.SkillControlsAvailable)
                ?? motion.Buttons;
            var deadline = lease.Drive?.Deadline(motion.Deadline, now) ?? motion.Deadline;
            if (buttons == InputButtons.None) lease.Receiver.NeutralizeBotControl(lease.Owner);
            else if (deadline <= now || !lease.Receiver.RenewBotControl(lease.Owner, buttons, deadline))
            {
                DisarmThinkingControl("The receiver rejected the current input.");
                return;
            }
            else if (buttons == InputButtons.ActionZ && lease.Maneuver.Candidate is { Action: ThinkingAction.MenuSelect, ElementId: { } id })
                thinkingConfirm = (frame.Sight.Scope.Visit, id, now);
            if (motion.BeginReading)
                gameTextReader.BeginInspection(frame.Sight.Scope.Context, lease.Maneuver.StartedAt, frame.Reading?.Lines ?? []);
            if (row is not null && previous is { } applied)
                lease.Recorder.RecordDecision(row, buttons, applied, frame.Sight.Scope.Context);
            if (motion.Status != lease.Status)
            {
                lease.Status = motion.Status;
                thinkingWindow?.SetStatus(motion.Status);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or JsonException)
        { DisarmThinkingControl($"Thinking action stopped. {error.Message}"); }
    }

    private (ThinkingFrame Frame, BotCaptureObservation? Row) GetThinkingObservation(
        ThinkingControl lease, ThinkingFrame frame, InputButtons? previous, double now)
    {
        if (!frame.Sight.Gameplay || lease.Plan.Scope != frame.Sight.Scope) return (frame, null);
        if (frame.Sight.Scope.Domain == BotCaptureDomain.Hacker) return (frame, frame.Authored);
        if (lease.Drive is null) return (frame, null);
        if (lease.VisualObservation is { IsCompleted: true } completed)
        {
            if (!completed.IsCompletedSuccessfully)
                throw new InvalidOperationException("Gameplay observations failed.", completed.Exception?.GetBaseException());
            lease.ReadyFrame = lease.ObservationFrame;
            lease.ReadyObservation = completed.Result;
            lease.VisualObservation = null;
        }
        if (lease.VisualObservation is null && !ReferenceEquals(lease.ObservationFrame, frame))
        {
            var buttons = previous ?? InputButtons.None;
            lease.ObservationFrame = frame;
            lease.VisualObservation = Task.Run(() =>
            {
                var row = lease.Visual.Observe(frame.Image, frame.Sight.CapturedAt, buttons,
                    image => Detect(image, 0).Detections, frame.Hud, frame.Menu, ControlClock).Observation;
                return row is null ? null
                    : (row with { Generation = frame.Sight.Scope.Generation }).WithSharedHackerPath(frame.Authored);
            });
        }
        return lease.ReadyFrame is { } ready && ready.Sight.Scope == frame.Sight.Scope && ready.Sight.IsFresh(now)
            ? (ready, lease.ReadyObservation) : (frame, null);
    }

    private static void RecordThinkingFrame(ThinkingControl lease, ThinkingFrame frame, BotCaptureObservation? row, double now)
    {
        if (lease.LastEvaluationFrame == frame.Image.CaptureId || !lease.Recorder.WantsSkillSample(frame.Sight.CapturedAt)) return;
        if (lease.Drive is not null && frame.Sight.Gameplay && row is null) return;
        lease.LastEvaluationFrame = frame.Image.CaptureId;
        var timing = new BotCaptureTiming(frame.Sight.CapturedAt, now, lease.Plan.Scope.Generation, frame.Sight.Scope.RoomIdentifier, 0);
        lease.Recorder.RecordFrame(frame.Image, timing, row, frame.Sight.Gameplay ? frame.Sight.Scope.Context : null,
            row?.DetectedTerrain?.Floors ?? [], frame.Authored?.AuthoredTerrain, null, RenderedFrameMarker.Decode(frame.Image), skill: true);
    }

    private void StopThinkingControl(string status, bool reportOutcome = false)
    {
        if (thinkingControl is not { } lease) return;
        thinkingControl = null;
        lease.Receiver.BotInputSent -= lease.RecordInput;
        lease.Receiver.EndBotControl(lease.Owner);
        if (lease.VisualObservation is { } pending) _ = ObserveBotCompletionAsync(pending);
        var now = ControlClock();
        if (reportOutcome && lease.Maneuver.Candidate.MenuPage is null)
            lastThinkingOutcome = (lease.Plan.Scope, lease.Plan.DecisionId, status);
        lease.Recorder.RecordSkill(lease.Plan, lease.Maneuver.Candidate, lease.Plan.Scope.Context, status, now);
        FinishBotEvaluation(lease.Recorder, now, reportOutcome ? "skill-finished" : "interrupted");
        thinkingWindow?.SetStatus(status);
        UpdateThinkingControlUi();
        if (thinkingControlAllowed) StartThinkingRequest();
    }

}
