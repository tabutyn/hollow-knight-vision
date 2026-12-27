using System.Diagnostics;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed record InputPathItem(string Path, string Name)
    {
        public override string ToString() => Name;
    }

    private static readonly IReadOnlyDictionary<Key, InputButtons> ReceiverKeys = new Dictionary<Key, InputButtons>
    {
        [Key.Left] = InputButtons.Left, [Key.Right] = InputButtons.Right,
        [Key.Up] = InputButtons.Up, [Key.Down] = InputButtons.Down,
        [Key.A] = InputButtons.ActionA, [Key.Z] = InputButtons.ActionZ, [Key.X] = InputButtons.ActionX,
        [Key.F] = InputButtons.QuickCast, [Key.C] = InputButtons.Dash, [Key.E] = InputButtons.SuperDash,
        [Key.D] = InputButtons.DreamNail, [Key.I] = InputButtons.Inventory, [Key.P] = InputButtons.PauseMenu
    };

    private WindowsGameControlForwarder? gameControls;
    private RecordedInputPathStore pathStore = null!;
    private readonly HashSet<Key> pressedGameKeys = [];
    private bool controlsChanging;
    private bool activatingGame;
    private bool reviewingRecording;
    private bool recordingChanging;
    private bool closeAfterControlsChange;
    private CancellationTokenSource? replayCancellation;
    private bool replayChanging => replayCancellation is not null;
    private IPointer? gamePointer;
    private bool pointerOverImage;
    private BgraFrame? lastControlFrame;
    private ulong controlCaptureGeneration;

    private void InitializeControls()
    {
        pathStore = new(Path.Combine(options.SupportRoot, "input-paths-v1"));
        KeyDown += PressControlKey;
        KeyUp += ReleaseControlKey;
        Deactivated += (_, _) => ReleaseControls();
        Viewport.LostFocus += (_, _) => ReleaseManualControls();
        Viewport.PointerPressed += PressGamePointer;
        Viewport.PointerMoved += MoveGamePointer;
        Viewport.PointerReleased += ReleaseGamePointer;
        Viewport.PointerExited += (_, _) => { if (gamePointer is null) ExitGamePointer(); };
        Viewport.PointerCaptureLost += (_, _) => { gamePointer = null; ExitGamePointer(); };
    }

    private void ShowControls(object? sender, RoutedEventArgs args)
    {
        Show(Workspace.Controls);
        Try(() => RefreshPaths());
    }

    private async void FocusCapturedGame(object? sender, RoutedEventArgs args)
    {
        if (activatingGame || launchingGame || capture.Sample is not { } sample || FrameTimestamp(sample.Frame) is null
            || replayChanging || botRun is not null || botDemonstration?.Receiver is not null || playerOpsBusy) return;
        activatingGame = true;
        try
        {
            ReleaseManualControls();
            var activated = await Task.Run(() => HollowKnightWindowLocator.TryActivateLinuxCaptureTarget(sample.Target));
            if (!closed) SetStatus(activated ? "Hollow Knight has keyboard focus."
                : "The window manager could not focus Hollow Knight. Select the game window directly.");
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally { activatingGame = false; }
    }

    private async void ToggleReceiver(object? sender, RoutedEventArgs args)
    {
        if (controlsChanging || launchingGame || recordingChanging || transferringLibrary || BotDemonstrationBusy || playerOpsBusy) return;
        if (gameControls is not null)
        {
            await DisconnectControlsAsync();
            return;
        }
        if (capture.Frame is null || StockGameSelected)
        {
            SetStatus("Wait for the modded game to appear in the preview.");
            return;
        }
        StartGameReceiver();
        Viewport.Focus();
        SetStatus("Connecting to the local mod receiver.");
    }

    private void StartGameReceiver()
    {
        if (gameControls is not null || StockGameSelected) return;
        gameControls = new(recordingPlatform: "linux", recordingMetadata: options.BuildInfo);
        gameControls.GroundTruthReceived += ReceiveControlTelemetry;
        gameControls.Start();
    }

    private async Task DisconnectControlsAsync()
    {
        if (gameControls is not { } active) return;
        EndLabelGamePause(randomize: false);
        pendingLabelRandomization = null;
        ReleaseControls();
        active.GroundTruthReceived -= ReceiveControlTelemetry;
        controlsChanging = true;
        gameControls = null;
        try
        {
            if ((trackingStepJob ?? liveReplayJob) is { } replay)
            {
                try { await replay; }
                catch (Exception error) { SetStatus(error.Message); }
            }
            if (active.IsRecording && !active.IsReplaying)
                await FinishRecordingAsync(active, cancelled: capture.Frame is null || !active.IsConnected);
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            try { await active.DisposeAsync(); }
            catch (Exception error) { SetStatus(error.Message); }
            if (ReferenceEquals(stepOwner, active)) stepOwner = null;
            controlsChanging = false;
        }
        if (closeAfterControlsChange) Close();
    }

    private void RefreshControls(DesktopCaptureSample? sample)
    {
        var frame = sample?.Frame;
        var active = gameControls;
        var connected = active?.IsConnected == true;
        var ready = connected && frame is not null;
        if (!ready && (lastControlFrame is not null || pressedGameKeys.Count != 0 || pointerOverImage))
        {
            ReleaseControls();
            controlFrames.Reset();
            Volatile.Write(ref latestMatched, null);
            controlCaptureGeneration++;
            lastControlFrame = null;
        }
        if (active is not null)
        {
            if (ready)
            {
                active.Heartbeat();
                if (frame != lastControlFrame)
                {
                    lastControlFrame = frame;
                    if (FrameTimestamp(frame!) is { } timestamp)
                    {
                        var rendered = RenderedFrameMarker.Decode(frame!);
                        if (active.IsRecording)
                            active.RecordVisualFrame(frame!, timestamp, timestamp, controlCaptureGeneration, rendered);
                        var movement = active.CaptureMovement();
                        if (rendered is { } marker && controlFrames.Append(new HackerCapturedFrame(
                            marker, frame!, timestamp, IntegratesAtlas: true, movement)) is { } match)
                            PublishMatchedFrame(match);
                        // The replay archive joins pixels and tracking by exact capture timestamp.
                        replayEvaluation?.Offer(sample!, timestamp, controlCaptureGeneration, movement, rendered);
                    }
                }
            }
            else if (active.IsRecording && !active.IsReplaying && !recordingChanging && !BotDemonstrationBusy)
                _ = StopInterruptedRecordingAsync(active);
        }
        RefreshBotPlayback(ready ? frame : null, active);
        RefreshThinkingControl();
        RefreshPlayerOpsUi();

        if (workspace != Workspace.Controls) return;
        var paused = active?.PauseState ?? GamePauseState.Unavailable;
        ReceiverStatus.Text = StockGameSelected ? "Normal Hollow Knight · native controls"
            : active is null ? "Receiver disconnected"
            : !connected ? "Waiting for the mod receiver on this machine"
            : !ready ? "Receiver connected · game preview unavailable"
            : paused == GamePauseState.Paused ? "Game paused" : "Receiver connected";
        ReceiverButton.Content = active is null ? "Connect receiver" : "Disconnect";
        ReceiverButton.IsEnabled = !controlsChanging && !launchingGame && !StockGameSelected
            && !recordingChanging && !BotDemonstrationBusy && !playerOpsBusy
            && (active is not null || frame is not null);
        FocusGameButton.IsEnabled = frame is not null && !launchingGame && !activatingGame && !replayChanging && botRun is null && !playerOpsBusy
            && botDemonstration?.Receiver is null && stepOwner is null;
        ReviewRecordingButton.IsEnabled = InputPaths.SelectedItem is InputPathItem && !recordingChanging
            && !replayChanging && !transferringLibrary && !reviewingRecording;
        PauseButton.Content = paused switch
        {
            GamePauseState.Pausing => "Pausing…",
            GamePauseState.Paused => "Resume game",
            GamePauseState.Resuming => "Resuming…",
            _ => "Pause game"
        };
        PauseButton.IsEnabled = ready && paused is GamePauseState.Ready or GamePauseState.Paused
            && active?.IsRecording != true && !replayChanging && !recordingChanging && !BotDemonstrationBusy && !playerOpsBusy && stepOwner is null;
        RecordButton.Content = active?.IsRecording == true && !replayChanging && !BotDemonstrationBusy ? "Stop recording" : "Record input";
        RecordButton.IsEnabled = ready && !recordingChanging && !replayChanging && botRun is null && !BotDemonstrationBusy && !playerOpsBusy
            && paused is GamePauseState.Unavailable or GamePauseState.Ready;
        ReplayButton.Content = replayChanging && trackingStepJob is null ? "Stop replay" : "Replay path";
        ReplayButton.IsEnabled = trackingStepJob is null && stepOwner is null
            && (replayChanging || ready && !recordingChanging && active?.IsRecording != true && botRun is null
                && !BotDemonstrationBusy && !playerOpsBusy && !transferringLibrary && !profileAtlasChanging
                && gameplayRecorder is null && gameplayOperation is null && atlasOperation is null
                && paused is GamePauseState.Unavailable or GamePauseState.Ready);
        ReplayFullTraceItem.IsEnabled = ReplayFailFastItem.IsEnabled = !replayChanging;
        ReplayBatchItem.IsEnabled = ReplayButton.IsEnabled && !replayChanging && InputPaths.SelectedItem is InputPathItem;
        OpenReplayReportItem.IsEnabled = !replayChanging && replayReport is not null;
        var runningStep = trackingStepJob is not null;
        var canStartStep = !replayChanging && CanStepReplay;
        StepReplayButton.Content = runningStep ? "Stop step" : "Step 1s";
        StepReplayButton.IsEnabled = runningStep && !leavingSteps || canStartStep;
        RestartStepsMenu.IsEnabled = canStartStep;
        StepReportsMenu.IsEnabled = stepReports is not null;
        LeaveStepsButton.IsVisible = stepOwner is not null;
        LeaveStepsButton.IsEnabled = !leavingSteps && !controlsChanging;
        OpenInputPathButton.IsEnabled = !replayChanging && !recordingChanging;
        InputPaths.IsEnabled = !replayChanging;
    }

    private static double? FrameTimestamp(BgraFrame frame)
    {
        var age = (DateTimeOffset.UtcNow - frame.ObservedAt).TotalSeconds;
        return age is >= 0 and <= 1 ? Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - age : null;
    }

    private void ReleaseControls()
    {
        replayCancellation?.Cancel();
        trialCheckpointCancellation?.Cancel();
        DisarmThinkingControl();
        StopBotPlayback();
        ReleaseManualControls();
        gameControls?.ReleaseAll();
    }

    private void ReleaseManualControls()
    {
        if (pressedGameKeys.Count > 0)
            gameControls?.ReleaseAll();
        pressedGameKeys.Clear();
        ExitGamePointer();
        var pointer = gamePointer;
        gamePointer = null;
        pointer?.Capture(null);
    }

    private bool AcceptsManualControls => workspace == Workspace.Controls && capture.Frame is not null
        && gameControls?.IsConnected == true && !replayChanging && !recordingChanging && !playerOpsBusy
        && stepOwner is null && !changingBotDemonstration && botDemonstration is not { Receiver: null };

    private void PressControlKey(object? sender, KeyEventArgs args)
    {
        if (!AcceptsManualControls || !Viewport.IsFocused || args.KeyModifiers != KeyModifiers.None
            || !ReceiverKeys.TryGetValue(args.Key, out var button)) return;
        DisarmThinkingControl("Manual input took over.");
        StopBotPlayback();
        if (pressedGameKeys.Add(args.Key))
            gameControls?.Press(button);
        args.Handled = true;
    }

    private void ReleaseControlKey(object? sender, KeyEventArgs args)
    {
        if (!pressedGameKeys.Remove(args.Key) || !ReceiverKeys.TryGetValue(args.Key, out var button)) return;
        gameControls?.Release(button);
        args.Handled = true;
    }

    private void PressGamePointer(object? sender, PointerPressedEventArgs args)
    {
        if (!AcceptsManualControls || botRun is not null || !args.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed
            || Viewport.ImagePosition(args.GetPosition(Viewport)) is not { } point) return;
        DisarmThinkingControl("Manual input took over.");
        Viewport.Focus();
        if (gameControls?.ForwardPointer("leftDown", point.X, point.Y, args.ClickCount) != true) return;
        pointerOverImage = true;
        gamePointer = args.Pointer;
        args.Pointer.Capture(Viewport);
        args.Handled = true;
    }

    private void MoveGamePointer(object? sender, PointerEventArgs args)
    {
        if (!AcceptsManualControls || botRun is not null || thinkingControl is not null) return;
        var dragging = gamePointer == args.Pointer;
        if (Viewport.ImagePosition(args.GetPosition(Viewport), clamp: dragging) is not { } point)
        {
            ExitGamePointer();
            return;
        }
        pointerOverImage = gameControls?.ForwardPointer(dragging ? "leftDragged" : "moved", point.X, point.Y) == true;
    }

    private void ReleaseGamePointer(object? sender, PointerReleasedEventArgs args)
    {
        if (gamePointer != args.Pointer) return;
        if (Viewport.ImagePosition(args.GetPosition(Viewport), clamp: true) is { } point)
            gameControls?.ForwardPointer("leftUp", point.X, point.Y);
        gamePointer = null;
        args.Pointer.Capture(null);
        args.Handled = true;
    }

    private void ExitGamePointer()
    {
        if (!pointerOverImage) return;
        pointerOverImage = false;
        gameControls?.ForwardPointer("exited", 0, 0);
    }

    private void TogglePause(object? sender, RoutedEventArgs args)
    {
        if (BotDemonstrationBusy || playerOpsBusy) return;
        StopBotPlayback();
        if (gameControls is not { } active || !active.SetLabelPauseActive(active.PauseState == GamePauseState.Ready))
            SetStatus("Pause requires an idle receiver with pause support.");
        Viewport.Focus();
    }

    private async void ToggleRecording(object? sender, RoutedEventArgs args)
    {
        if (gameControls is not { } active || recordingChanging || replayChanging || controlsChanging
            || BotDemonstrationBusy || playerOpsBusy) return;
        recordingChanging = true;
        try
        {
            ReleaseControls();
            if (active.IsRecording) await FinishRecordingAsync(active);
            else if (await active.StartRecordingAsync(visualArchiveRoot: pathStore.RootDirectory))
                SetStatus("Recording input, receiver telemetry and game frames.");
            else SetStatus("Recording needs an idle mod receiver with checkpoint support.");
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            recordingChanging = false;
            if (closeAfterControlsChange) Close();
            if (workspace == Workspace.Controls) Viewport.Focus();
        }
    }

    private async Task StopInterruptedRecordingAsync(WindowsGameControlForwarder active)
    {
        recordingChanging = true;
        try { await FinishRecordingAsync(active, cancelled: true); }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            recordingChanging = false;
            if (closeAfterControlsChange) Close();
        }
    }

    private async Task FinishRecordingAsync(WindowsGameControlForwarder active, bool cancelled = false)
    {
        if (await active.StopRecordingAsync(cancelled) is not { } recording) return;
        var path = await Task.Run(() => pathStore.Save(recording));
        RefreshPaths(path);
        SetStatus(cancelled ? $"Saved interrupted recording to {path}" : $"Saved recording to {path}");
    }

    private void RefreshPaths(string? select = null)
    {
        var selected = select ?? (InputPaths.SelectedItem as InputPathItem)?.Path;
        var paths = Directory.Exists(pathStore.RootDirectory)
            ? Directory.EnumerateFiles(pathStore.RootDirectory, "path-*.json").OrderDescending(StringComparer.Ordinal)
                .Select(path => new InputPathItem(path, Path.GetFileNameWithoutExtension(path))).ToList()
            : [];
        if (selected is not null && File.Exists(selected) && paths.All(item => item.Path != selected))
            paths.Insert(0, new InputPathItem(selected, Path.GetFileNameWithoutExtension(selected)));
        InputPaths.ItemsSource = paths;
        InputPaths.SelectedItem = paths.FirstOrDefault(item => item.Path == selected) ?? paths.FirstOrDefault();
    }

    private async void OpenInputPath(object? sender, RoutedEventArgs args)
    {
        if (replayChanging || recordingChanging) return;
        try
        {
            using var selection = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open recorded input path",
                FileTypeFilter = [new FilePickerFileType("Input path JSON") { Patterns = ["*.json"] }]
            })).SingleOrDefault();
            if (selection is null) return;
            var path = selection.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local input path.");
            var recording = await Task.Run(() => pathStore.Load(path));
            RefreshPaths(path);
            SetStatus($"Opened {recording.Duration:F1} seconds of recorded input.");
        }
        catch (Exception error) { SetStatus(error.Message); }
    }

    private async void ReviewRecording(object? sender, RoutedEventArgs args)
    {
        if (recordingChanging || replayChanging || transferringLibrary || reviewingRecording
            || InputPaths.SelectedItem is not InputPathItem selection) return;
        reviewingRecording = true;
        try
        {
            var (path, archive) = await Task.Run(() =>
            {
                var recording = pathStore.Load(selection.Path);
                var summary = recording.VisualFrameArchive
                    ?? throw new InvalidDataException("This input path has no saved frame archive.");
                var reader = new VisualReplayArchiveReader(Path.GetDirectoryName(selection.Path)!, summary,
                    recording.Id, requireComplete: false);
                return (recording, reader);
            });
            if (closed) return;
            var frame = await new RecordingReviewWindow(archive, selection.Path,
                Path.Combine(options.SupportRoot, RecordingTrackingReplay.LibraryDirectoryName),
                Path.Combine(packageRoot, "diagnostics", "score-visual-replay.py"), InspectRecordingGround)
                .ShowDialog<BgraFrame?>(this);
            if (frame is null || !MayReplaceEditor()) return;
            ResetEditor();
            frozen = frame;
            frozenCaptureGroup = path.SourcePathId ?? path.Id;
            Show(Workspace.Labels);
            SetStatus("Recorded frame opened for labeling.");
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally { reviewingRecording = false; }
    }

    private async void ToggleReplay(object? sender, RoutedEventArgs args)
    {
        if (replayChanging)
        {
            replayCancellation?.Cancel();
            return;
        }
        await StartLiveReplayAsync();
    }

    private async Task StartLiveReplayAsync(int? batchRuns = null)
    {
        if (!ReplayButton.IsEnabled || replayChanging || gameControls is not { } active) return;
        if (InputPaths.SelectedItem is not InputPathItem selected)
        {
            SetStatus("Record a new path or open an existing recording.");
            return;
        }
        if (capture.Sample is not { } sample || FrameTimestamp(sample.Frame) is null) return;
        ReleaseControls();
        Viewport.Focus();
        using var cancellation = new CancellationTokenSource();
        replayCancellation = cancellation;
        SetStatus("Preparing the selected input replay…");
        try
        {
            liveReplayJob = RunLiveReplayAsync(active, sample, selected.Path, replayFailFast, batchRuns, cancellation);
            await liveReplayJob;
        }
        catch (OperationCanceledException)
        {
            RefreshPaths();
            SetStatus("Input replay stopped.");
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            liveReplayJob = null;
            replayCancellation = null;
        }
    }
}
