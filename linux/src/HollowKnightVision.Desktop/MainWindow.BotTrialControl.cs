using System.Text.Json;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed record TrialReturnPoint(Guid Session, Guid? Profile, DesktopCaptureTarget Target,
        RecordedGameCheckpoint Checkpoint);

    private static readonly TimeSpan TrialTelemetryAge = TimeSpan.FromSeconds(.5);
    private static readonly JsonSerializerOptions TrialJson = new(JsonSerializerDefaults.Web);
    private BotTrialControl? trialControl;
    private TrialReturnPoint? trialReturnPoint;
    private CancellationTokenSource? trialCheckpointCancellation;

    private void StartTrialControl()
    {
        try
        {
            trialControl = new BotTrialControl((command, token) =>
                Dispatcher.UIThread.InvokeAsync<Task<BotTrialReply>>(
                    () => HandleTrialCommandAsync(command, token), DispatcherPriority.Normal, token).GetTask().Unwrap());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus($"Bot trial control could not start. {error.Message}");
        }
    }

    private bool CanUseTrialCheckpoint(bool owningRequest = false) => IsActive && !closed && workspace == Workspace.Controls
        && capture.Sample is { NativeInput: null } sample && FrameTimestamp(sample.Frame) is not null
        && gameControls is { CanUseTrialCheckpoint: true } active
        && active.TryGetFreshGroundTruth(TrialTelemetryAge, out var truth) && truth.AtlasGameplayActive == true
        && !activatingGame && !controlsChanging && !recordingChanging && !replayChanging && !transferringLibrary && !preparingFreshBotTrial
        && !BotDemonstrationBusy && !playerOpsBusy && botRun is null && !thinkingControlAllowed && thinkingControl is null
        && atlasOperation is null && !atlasLive && gameplayOperation is null && !gameplayMapping
        && gameplayRecorder is null && !finishingGameplayRecording
        && (owningRequest || trialCheckpointCancellation is null) && pressedGameKeys.Count == 0 && gamePointer is null;

    private TrialReturnPoint? CurrentTrialReturnPoint()
    {
        return trialReturnPoint is { } point && point.Profile == gameTextReader.Profile?.Id
            && point.Target == capture.Sample?.Target && gameControls is { } active
            && active.TryGetFreshGroundTruth(TrialTelemetryAge, out var truth) && truth.SessionId == point.Session
            ? point : null;
    }

    private async Task<BotTrialReply> HandleTrialCommandAsync(BotTrialCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (command.Kind == BotTrialCommandKind.Status) return new(true, Status: ReadTrialStatus());
        if (command.Kind == BotTrialCommandKind.Stop)
        {
            DisarmThinkingControl("Thinking stopped.");
            StopBotPlayback("Bot stopped.", "local-control");
            return new(true);
        }
        if (!CanUseTrialCheckpoint() || gameControls is not { } active || capture.Sample is not { } sample)
            return new(false, "Focus Vision in Controls during modded gameplay and stop active controls before using a trial checkpoint.");

        var prior = CurrentTrialReturnPoint();
        if (command.Kind == BotTrialCommandKind.MarkReturn && prior is not null)
            return new(false, "A return point is already marked for this playthrough.");
        if (command.Kind == BotTrialCommandKind.Return && prior is null)
            return new(false, "There is no marked return point for this playthrough and receiver session.");

        var profile = gameTextReader.Profile?.Id;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        trialCheckpointCancellation = cancellation;
        var operation = cancellation.Token;
        try
        {
            var restore = command.Kind == BotTrialCommandKind.Return ? prior!.Checkpoint : null;
            if (command.Kind == BotTrialCommandKind.RestoreStart)
            {
                restore = await Task.Run(() => pathStore.LoadNamed(command.FileName!).StartCheckpoint, operation);
                if (restore is null) return new(false, "The saved input replay has no start checkpoint.");
            }
            operation.ThrowIfCancellationRequested();
            if (!CanUseTrialCheckpoint(owningRequest: true) || !ReferenceEquals(active, gameControls)
                || capture.Sample?.Target != sample.Target || profile != gameTextReader.Profile?.Id)
                return new(false, "Gameplay or the active playthrough changed before using the checkpoint.");

            var result = await active.UseTrialCheckpointAsync(restore,
                command.Kind == BotTrialCommandKind.Return ? prior!.Session : null, operation);
            if (command.Kind == BotTrialCommandKind.MarkReturn)
            {
                operation.ThrowIfCancellationRequested();
                trialReturnPoint = new(result.Session, profile, sample.Target, result.Checkpoint);
                SetStatus("Marked a return point for this trial.");
            }
            else
            {
                if (command.Kind == BotTrialCommandKind.Return) trialReturnPoint = null;
                controlFrames.Reset();
                Volatile.Write(ref latestMatched, null);
                controlCaptureGeneration++;
                ResetGameTextCapture();
                SetStatus(command.Kind == BotTrialCommandKind.Return ? "Returned to the marked checkpoint."
                    : "Restored the recording's start checkpoint.");
            }
            return new(true);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            return new(false, "The trial command was cancelled.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or TimeoutException or ArgumentException)
        {
            return new(false, error.Message);
        }
        finally
        {
            trialCheckpointCancellation = null;
        }
    }

    private JsonElement ReadTrialStatus()
    {
        var run = botRun;
        var skill = thinkingControl;
        var receiver = gameControls;
        var update = run?.Update;
        var playing = update?.Decision is { } decision && decision.Deadline > ControlClock();
        var truth = receiver is not null && receiver.TryGetFreshGroundTruth(TrialTelemetryAge, out var current) ? current : null;
        var evaluationPose = truth is { HeroAvailable: true }
            ? new { scene = truth.SceneName, x = truth.HeroX, y = truth.HeroY, truth.Grounded } : null;
        return JsonSerializer.SerializeToElement(new
        {
            active = run is not null || skill is not null,
            phase = run?.Startup?.Session.Phase.ToString()
                ?? (skill is not null || playing ? "playing" : run is null ? "idle" : "waiting-for-gameplay"),
            status = Status.Text, ready = CanUseTrialCheckpoint(), applicationActive = IsActive,
            capture = capture.Sample is { } sample && FrameTimestamp(sample.Frame) is not null,
            pause = (receiver?.PauseState ?? GamePauseState.Unavailable).ToString(),
            gameContext = truth?.AtlasGameplayActive == true ? "game" : gameTextMenu,
            trialReturnPoint = CurrentTrialReturnPoint() is not null,
            botActive = skill is not null || playing, botDecisions = run?.Decisions ?? 0,
            botStatus = update?.StatusAt(ControlClock()), botAction = update?.Decision?.Action.Values,
            terrainSource = run?.LastDecisionObservation?.TerrainSource, humanTerrainSlots = run?.LastDecisionObservation?.HumanTerrainCount,
            archivePath = lastBotDemoArchive, evaluationPath = lastEvaluationPath, evaluationPending = !botEvaluationWrites.IsCompleted,
            pathRecording = receiver?.IsRecording == true, learningRecording = botDemonstration is not null,
            botDomain = (run?.Domain ?? skill?.Plan.Scope.Domain)?.ToString().ToLowerInvariant(),
            skillCandidate = skill?.Maneuver.Candidate.Id,
            inputPath = (InputPaths.SelectedItem as InputPathItem)?.Path, evaluationPose
        }, TrialJson);
    }
}
