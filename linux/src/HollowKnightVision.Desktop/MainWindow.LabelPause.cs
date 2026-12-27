using System.Diagnostics;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed class LabelGamePause(WindowsGameControlForwarder receiver, DesktopCaptureTarget target,
        PlayerOpsScope? playerOps)
    {
        internal WindowsGameControlForwarder Receiver { get; } = receiver;
        internal DesktopCaptureTarget Target { get; } = target;
        internal PlayerOpsScope? PlayerOps { get; } = playerOps;
        internal long StartedAt { get; } = Stopwatch.GetTimestamp();
        internal DateTimeOffset? FrameAfter { get; set; }
        internal bool Captured { get; set; }
        internal bool RandomizeOnResume { get; set; }
    }

    private static readonly TimeSpan LabelPauseTimeout = TimeSpan.FromSeconds(4);
    private LabelGamePause? labelGamePause;
    private (PlayerOpsScope Scope, long StartedAt)? pendingLabelRandomization;

    // True means the receiver owns this capture or its current state prevents requesting it.
    private bool BeginLabelGamePause(DesktopCaptureSample sample)
    {
        if (StockGameSelected || gameControls is not { IsConnected: true } receiver) return false;
        var state = receiver.PauseState;
        if (state is GamePauseState.Pausing or GamePauseState.Resuming || receiver.IsRecording || BotDemonstrationBusy
            || replayChanging || recordingChanging || playerOpsBusy || trialCheckpointCancellation is not null)
        {
            SetStatus("Capture a label when the mod receiver is idle.");
            return true;
        }
        if (state is GamePauseState.Unavailable or GamePauseState.Paused) return false;
        ReleaseControls();
        var playerOps = CurrentPlayerOpsScope();
        if (!receiver.SetLabelPauseActive(true))
        {
            SetStatus("The receiver could not start a labeling pause.");
            return true;
        }
        labelGamePause = new(receiver, sample.Target, playerOps);
        SetStatus("Waiting for Hollow Knight to confirm the labeling pause…");
        return true;
    }

    private void RefreshLabelGamePause(DesktopCaptureSample? sample)
    {
        RefreshLabelRandomization();
        if (labelGamePause is not { } pause) return;
        var state = pause.Receiver.PauseState;
        if (!ReferenceEquals(gameControls, pause.Receiver) || !pause.Receiver.IsConnected
            || sample is null || sample.Target != pause.Target || state == GamePauseState.Unavailable
            || pause.Captured && state != GamePauseState.Paused)
        {
            EndLabelGamePause(randomize: false);
            SetStatus(pause.Captured ? "Label frame retained. The game pause ended."
                : "The receiver or captured window changed before the labeling pause completed.");
            return;
        }
        if (state == GamePauseState.Ready)
        {
            EndLabelGamePause(randomize: false);
            SetStatus("Hollow Knight declined the labeling pause.");
            return;
        }
        if (pause.Captured) return;
        if (dirty || Stopwatch.GetElapsedTime(pause.StartedAt) >= LabelPauseTimeout)
        {
            EndLabelGamePause(randomize: false);
            SetStatus(dirty ? "Labels changed while waiting. The capture was canceled."
                : "The receiver did not confirm a paused frame in time.");
            return;
        }
        if (state != GamePauseState.Paused) return;
        pause.FrameAfter ??= DateTimeOffset.UtcNow;
        if (sample.Frame.ObservedAt < pause.FrameAfter || FrameTimestamp(sample.Frame) is null) return;
        pause.Captured = true;
        FreezeLabelFrame(sample.Frame);
        SetStatus("Game paused for labeling. Switch workspaces to resume.");
    }

    private void EndLabelGamePause(bool randomize)
    {
        if (labelGamePause is not { } pause) return;
        labelGamePause = null;
        if (!pause.Receiver.SetLabelPauseActive(false)) return;
        if (randomize && pause.RandomizeOnResume && pause.PlayerOps is { } scope)
            pendingLabelRandomization = (scope, Stopwatch.GetTimestamp());
    }

    private void RefreshLabelRandomization()
    {
        if (pendingLabelRandomization is not { } pending) return;
        if (Stopwatch.GetElapsedTime(pending.StartedAt) >= LabelPauseTimeout
            || !ReferenceEquals(gameControls, pending.Scope.Receiver) || capture.Sample?.Target != pending.Scope.Target)
        {
            pendingLabelRandomization = null;
            return;
        }
        if (CurrentPlayerOpsScope() is not { } current) return;
        pendingLabelRandomization = null;
        if (current == pending.Scope) _ = RunPlayerOpsAsync(PlayerToolAction.Randomize);
    }
}
