using Avalonia.Interactivity;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed class LiveBotDemonstration(BotCaptureSession session, DesktopCaptureTarget target,
        long generation, WindowsGameControlForwarder? receiver,
        Func<BgraFrame, AutoNavigationRunner.StartupStencilEvidence> stencils,
        AtlasPathLinkStore links)
    {
        private readonly BotVisualGymObservationSource visual = new();
        private readonly BotHackerVisit? visualPath = receiver is null ? null : new(session.Authored, links);
        private readonly Dictionary<string, int> rooms = new(StringComparer.Ordinal);

        internal BotCaptureSession Session { get; } = session;
        internal DesktopCaptureTarget Target { get; } = target;
        internal WindowsGameControlForwarder? Receiver { get; } = receiver;
        internal Task<bool>? VisualJob { get; set; }
        internal long LastInputFrame { get; set; }
        internal long LastVisualFrame { get; set; }
        internal long LastHackerFrame { get; set; }
        internal int VisualFrames { get; set; }
        internal int HackerFrames { get; set; }

        internal BotHackerCaptureFrame? Project(HackerMatchedFrame? match, HackerAtlasObjectives objectives,
            HackerAtlasOutput? atlas)
        {
            if (Receiver is null || match is not { Sample.AtlasGameplayActive: true }
                || string.IsNullOrWhiteSpace(match.Sample.SceneName)
                || match.Capture.CapturedAt < Session.StartedAt
                || ControlClock() - match.Capture.CapturedAt > BotRecordingContract.MaximumCaptureAge) return null;
            var scene = match.Sample.SceneName;
            if (!rooms.TryGetValue(scene, out var id)) rooms[scene] = id = rooms.Count + 1;
            var room = atlas?.Rooms.FirstOrDefault(item => item.SceneName == scene);
            var key = room?.Id.ToString("D").ToUpperInvariant() ?? $"scene/{scene}";
            return new(match, generation, id, key, objectives.SelectedFor(scene), objectives.IsAutomatic(scene), room);
        }

        internal bool WantsVisual(double timestamp) => Session.WantsFrame(generation, timestamp);

        internal bool RecordVisual(BgraFrame frame, double timestamp, InputButtons buttons, BotHackerCaptureFrame? matched,
            Func<BgraFrame, IReadOnlyList<ObjectDetection>> detect)
        {
            var stencil = stencils(frame);
            var exact = matched?.Match.Capture.Image.CaptureId == frame.CaptureId ? matched : null;
            if (exact is not null) timestamp = exact.Match.Capture.CapturedAt;
            var reading = visual.Observe(frame, timestamp, buttons, detect, stencil.Hud, stencil.Menu, ControlClock);
            if (reading.Observation is not { } row) return false;
            var authored = exact is null ? null : visualPath?.ObserveMatched(exact, row.AvailableAt);
            return Session.TryRecord(frame, (row with { Generation = generation }).WithSharedHackerPath(authored), exact: null);
        }
    }

    private LiveBotDemonstration? botDemonstration;
    private bool changingBotDemonstration;
    private bool closeAfterBotDemonstration;
    private bool BotDemonstrationBusy => botDemonstration is not null || changingBotDemonstration;

    private bool CanStartBotDemonstration => !changingBotDemonstration && !recordingChanging && !controlsChanging && !playerOpsBusy
        && !replayChanging && !transferringLibrary && botRun is null && capture.Frame is not null
        && (gameControls is null || gameControls is { IsConnected: true, IsRecording: false,
            PauseState: GamePauseState.Unavailable or GamePauseState.Ready });

    private async void ToggleBotDemonstration(object? sender, RoutedEventArgs args)
    {
        if (changingBotDemonstration) return;
        if (botDemonstration is not null)
        {
            await FinishBotDemonstrationAsync(completed: true);
            return;
        }
        if (!CanStartBotDemonstration || capture.Sample is not { } sample) return;

        var receiver = gameControls;
        var recordingStarted = false;
        changingBotDemonstration = true;
        ReleaseManualControls();
        SetStatus("Preparing the bot demonstration…");
        try
        {
            var (labels, links, stencils) = await Task.Run(() =>
            {
                var ground = new GroundTruthLineStore(Path.Combine(options.SupportRoot, GroundTruthLineStore.Filename)).Load();
                var paths = new AtlasPathLinkStore(Path.Combine(options.SupportRoot, AtlasPathLinkStore.Filename));
                if (receiver is not null && paths.Issue is { } issue) throw new InvalidDataException(issue);
                return (ground, paths, AutoNavigationRunner.CreateGymStencilSource(options.SupportRoot));
            });
            if (closeAfterBotDemonstration) return;
            if (receiver is not null)
            {
                recordingStarted = await receiver.StartRecordingAsync(visualArchiveRoot: pathStore.RootDirectory);
                if (!recordingStarted || receiver.Recording is null)
                    throw new InvalidOperationException("Modded demonstrations need an idle receiver with checkpoint support.");
            }
            if (capture.Sample is not { } current || current.Target != sample.Target
                || FrameTimestamp(current.Frame) is null || receiver?.IsConnected == false)
                throw new InvalidOperationException("The captured game became unavailable while starting the demonstration.");

            var path = receiver?.Recording;
            var generation = (long)controlCaptureGeneration;
            var session = new BotCaptureSession(BotDemoRoot, receiver is null ? "normal" : "modded", "visual",
                generation, path?.StartedAt ?? ControlClock(), labels, path?.Id, paired: path.HasValue,
                replayRoot: pathStore.RootDirectory, hackerPathLinks: links, observationClock: ControlClock,
                nativeInputSource: "x11-focused-keyboard");
            botDemonstration = new(session, current.Target, generation, receiver, stencils, links);
            if (receiver is not null) Viewport.Focus();
            SetStatus(receiver is null ? "Recording a Gameplay demonstration. Play in the game window."
                : "Recording a modded demonstration. Play from the preview.");
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            try
            {
                if (recordingStarted && botDemonstration is null && receiver is not null)
                    await FinishRecordingAsync(receiver, cancelled: true);
            }
            catch (Exception error) { SetStatus(error.Message); }
            changingBotDemonstration = false;
            if (closeAfterBotDemonstration) Close();
        }
    }

    private void RefreshBotDemonstration(DesktopCaptureSample? sample)
    {
        var run = botDemonstration;
        if (workspace == Workspace.Controls)
        {
            BotDemoButton.Content = run is not null ? "Stop demo" : changingBotDemonstration ? "Saving demo…" : "Record demo";
            BotDemoButton.IsEnabled = !changingBotDemonstration && (run is not null || CanStartBotDemonstration);
            BotDemoStatus.IsVisible = run is not null;
            BotDemoStatus.Text = run is null ? "" : run.Receiver is null && sample?.NativeInput is null
                ? "Waiting for game focus."
                : $"Samples · Gameplay {run.VisualFrames:N0}" + (run.Receiver is null ? "" : $" · Hacker {run.HackerFrames:N0}");
        }
        if (run is null) return;
        if (sample is null || sample.Target != run.Target || FrameTimestamp(sample.Frame) is not { } timestamp
            || run.Receiver is { } receiver && (!ReferenceEquals(receiver, gameControls) || !receiver.IsConnected || !receiver.IsRecording))
        {
            _ = FinishBotDemonstrationAsync(completed: false, interruption: "The game or receiver connection was lost.");
            return;
        }
        if (run.VisualJob is { IsCompleted: true } completed)
        {
            run.VisualJob = null;
            if (!completed.IsCompletedSuccessfully)
            {
                _ = FinishBotDemonstrationAsync(completed: false,
                    interruption: completed.Exception?.GetBaseException().Message ?? "Visual observations stopped.");
                return;
            }
            if (completed.Result) run.VisualFrames++;
        }

        if (ProfileAtlasHeld) return;
        var frame = sample.Frame;
        if (run.Receiver is null && frame.CaptureId != run.LastInputFrame)
        {
            run.LastInputFrame = frame.CaptureId;
            run.Session.ObserveNativeInput(sample.NativeInput, timestamp);
        }
        var buttons = run.Receiver is null ? sample.NativeInput : run.Receiver.CaptureMovement();
        // The paired input path describes preview controls. A physically focused
        // game can receive native keys outside that path.
        if (!buttons.HasValue || run.Receiver is not null && sample.NativeInput.HasValue) return;
        var matched = run.Project(Volatile.Read(ref latestMatched), Volatile.Read(ref atlasObjectives), Volatile.Read(ref atlasSnapshot));
        if (matched is { } hacker && hacker.Match.Capture.Image.CaptureId != run.LastHackerFrame)
        {
            run.LastHackerFrame = hacker.Match.Capture.Image.CaptureId;
            if (run.Session.TryQueueHacker(hacker)) run.HackerFrames++;
        }
        if (run.VisualJob is not null || frame.CaptureId == run.LastVisualFrame || !run.WantsVisual(timestamp)) return;
        run.LastVisualFrame = frame.CaptureId;
        run.VisualJob = Task.Run(() => run.RecordVisual(frame, timestamp, buttons.Value, matched,
            image => Detect(image, 0).Detections));
    }

    private bool FinishBotDemonstrationBeforeClose()
    {
        if (!BotDemonstrationBusy) return false;
        closeAfterBotDemonstration = true;
        if (!changingBotDemonstration) _ = FinishBotDemonstrationAsync(completed: true);
        return true;
    }

    private async Task FinishBotDemonstrationAsync(bool completed, string? interruption = null)
    {
        if (changingBotDemonstration || botDemonstration is not { } run) return;
        changingBotDemonstration = true;
        botDemonstration = null;
        var stoppedAt = ControlClock();
        ReleaseManualControls();
        SetStatus("Saving demonstration evidence…");
        var finishing = false;
        try
        {
            RecordedInputPath? path = null;
            if (run.Receiver is { } receiver)
            {
                completed &= receiver.IsConnected && receiver.IsRecording;
                path = await receiver.StopRecordingAsync(cancelled: !completed);
                if (path is not null)
                {
                    var output = await Task.Run(() => pathStore.Save(path));
                    if (workspace == Workspace.Controls) RefreshPaths(output);
                }
            }
            if (run.VisualJob is { } pending) await pending;
            finishing = true;
            var result = await run.Session.FinishAsync(stoppedAt, path, completed);
            var names = result.Published.Select(clip => clip.BotDomain == "hacker" ? "Hacker" : "Gameplay");
            var status = result.Published.Count > 0 ? $"Saved {string.Join(" and ", names)} bot demonstrations."
                : interruption is not null ? $"Demonstration discarded. {interruption}"
                : completed ? "No usable terrain and input observations were saved." : "Demonstration was interrupted.";
            SetStatus(status);
        }
        catch (Exception error)
        {
            var message = error.Message;
            if (!finishing)
            {
                try { await run.Session.FinishAsync(stoppedAt, null, completed: false); }
                catch (Exception cleanup) { message += $" {cleanup.Message}"; }
            }
            SetStatus(message);
        }
        finally
        {
            changingBotDemonstration = false;
            if (closeAfterBotDemonstration) Close();
            else if (workspace == Workspace.Bot) await RefreshBotTrainingAsync();
        }
    }
}
