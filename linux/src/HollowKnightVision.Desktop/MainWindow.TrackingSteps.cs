using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private TrackingStepCapture? stepCapture;
    private WindowsGameControlForwarder? stepOwner;
    private Task? trackingStepJob;
    private bool leavingSteps;
    private string? stepReports;

    private bool CanStepReplay => !leavingSteps && !controlsChanging && !launchingGame && !recordingChanging
        && !transferringLibrary && !BotDemonstrationBusy && !playerOpsBusy && !profileAtlasChanging
        && botRun is null && gameplayRecorder is null && atlasOperation is null && gameplayOperation is null
        && InputPaths.SelectedItem is InputPathItem && capture.Sample is { } sample && FrameTimestamp(sample.Frame) is not null
        && gameControls is { IsConnected: true, IsRecording: false, PauseState: GamePauseState.Ready or GamePauseState.Paused };

    private async void ToggleTrackingStep(object? sender, RoutedEventArgs args)
    {
        if (trackingStepJob is not null) replayCancellation?.Cancel();
        else await RunTrackingStepAsync(restart: false);
    }

    private async void RestartTrackingSteps(object? sender, RoutedEventArgs args) => await RunTrackingStepAsync(restart: true);

    private async Task RunTrackingStepAsync(bool restart)
    {
        if (replayChanging || !CanStepReplay || gameControls is not { } active || InputPaths.SelectedItem is not InputPathItem selected) return;
        ReleaseControls();
        using var cancellation = new CancellationTokenSource();
        replayCancellation = cancellation;
        SetStatus("Reading the recording and checking the tracking replay inputs…");
        try
        {
            trackingStepJob = ExecuteTrackingStepAsync(active, selected.Path, restart, cancellation.Token);
            await trackingStepJob;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { SetStatus("Tracking step stopped."); }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            trackingStepJob = null;
            replayCancellation = null;
        }
    }

    private async Task ExecuteTrackingStepAsync(WindowsGameControlForwarder active, string selectedPath, bool restart, CancellationToken token)
    {
        var (source, sourceHash, conditions) = await Task.Run(() =>
        {
            var source = pathStore.Load(selectedPath);
            if (source.StartCheckpoint is null) throw new InvalidDataException("Step replay needs a recording with a start checkpoint.");
            if (source.Duration < .05) throw new InvalidDataException("Record at least .05 seconds to step through the input path.");
            _ = InputPathPlayback.Poses(source);
            using var stream = File.OpenRead(selectedPath);
            return (source, Convert.ToHexString(SHA256.HashData(stream)), TrackingConditionsHash(token));
        }, token);
        token.ThrowIfCancellationRequested();
        var root = Path.Combine(options.SupportRoot, "tracking-steps", source.Id.ToString("N"));
        Directory.CreateDirectory(root);
        using var sessionLock = File.Open(Path.Combine(root, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var pointer = Path.Combine(root, "current-linux.txt");
        var session = restart || !File.Exists(pointer) ? Guid.NewGuid().ToString("N") : File.ReadAllText(pointer).Trim();
        if (!Guid.TryParseExact(session, "N", out _)) throw new InvalidDataException("Invalid tracking step session. Choose Restart steps.");
        var store = new TrackingStepStore(Path.Combine(root, session));
        var manifest = store.Exists ? store.Load(sourceHash, conditions) : null;
        var second = manifest?.Accepted.Length ?? 0;
        stepReports = store.DirectoryPath;
        if (source.Duration - second < .05)
        {
            SetStatus("All recorded seconds passed the tracking gate.");
            return;
        }
        var checkpoint = manifest is null ? source.StartCheckpoint!
            : second == 0 ? manifest.StartCheckpoint : manifest.Accepted[^1].EndCheckpoint;
        var slice = TrackingStepPath.Slice(source, second, checkpoint);
        var frames = ControlledFrameReplay.Frames(source, second);
        var stencils = await Task.Run(() => AutoNavigationRunner.CreateGymStencilSource(options.SupportRoot), token);
        var step = new TrackingStepCapture(second, frames.Length, stencils, frame => Detect(frame, 0).Detections);
        var temporary = pointer + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, session);
        File.Move(temporary, pointer, overwrite: true);
        RecordedGameCheckpoint? endpoint = null;
        RecordedGameCheckpoint? restoredStart = null;
        string? failure = null;
        var started = false;
        stepOwner = active;
        SetStatus($"Preparing second {second + 1}. The receiver will pause the game and restore the replay checkpoint.");
        try
        {
            await active.ReplayStepAsync(slice, async stop =>
            {
                var restoredAt = ControlClock();
                Volatile.Write(ref stepCapture, step);
                var seeds = await step.SeedAsync(restoredAt, stop).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                manifest ??= store.Initialize(sourceHash, conditions, restoredStart ?? checkpoint, seeds);
                var state = store.Rehydrate(manifest);
                manifest = state.Manifest;
                step.Ready(state.Processor, state.Alignment);
            }, _ =>
            {
                started = true;
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(stepOwner, active) && Volatile.Read(ref stepCapture) == step)
                        SetStatus($"Checking second {second + 1} across {frames.Length} controlled game frames.");
                });
            }, frames, step.ScoreAsync, value => endpoint = value, value => restoredStart = value, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { failure = "Step cancelled."; }
        catch (Exception error) { failure = error.Message; }
        finally { Volatile.Write(ref stepCapture, null); }
        var attempt = step.Finish();
        if (failure is null && attempt.Passed && !token.IsCancellationRequested && endpoint is not null && manifest is not null)
        {
            await Task.Run(() => store.Accept(manifest, attempt, endpoint));
            SetStatus($"Second {second + 1} passed all {frames.Length} frames. Checkpoint saved. Game paused.");
        }
        else
        {
            var message = failure ?? attempt.Failure ?? "Stopped before saving the checkpoint.";
            await Task.Run(() => store.SaveAttempt(attempt with { Failure = message }));
            SetStatus(started ? $"Second {second + 1} stopped. {message}"
                : $"Second {second + 1} could not start. {message}");
        }
    }

    private async void LeaveTrackingSteps(object? sender, RoutedEventArgs args)
    {
        if (leavingSteps || stepOwner is not { } active) return;
        leavingSteps = true;
        try
        {
            replayCancellation?.Cancel();
            if (trackingStepJob is { } pending) await pending;
            if (ReferenceEquals(active, gameControls)) await active.LeaveStepReplayAsync();
            stepOwner = null;
            atlasLastCapture = ControlClock();
            gameplayGeneration++;
            lastGameplayFrame = null;
            SetStatus("Left tracking steps. Saved checkpoints are available for the next replay.");
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally { leavingSteps = false; }
    }

    private void OpenTrackingStepReports(object? sender, RoutedEventArgs args)
    {
        if (stepReports is not { } directory || !Directory.Exists(directory)) return;
        Try(() =>
        {
            using var process = Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { directory } });
        });
    }

    private string TrackingConditionsHash(CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("linux;controlled-frame-v2;30fps;5px;33.333ms;"));
        var root = options.SupportRoot;
        foreach (var file in AutoNavigationRunner.GymStencilInputs(root).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            AddFile(file, Path.GetRelativePath(root, file));
        var activeModels = modelVersions.ActiveModelArtifacts();
        if (activeModels.Count == 0)
        {
            var bundled = Path.Combine(packageRoot, "models", "shared-object-model");
            AddFile(Path.Combine(bundled, "Detector.onnx"), "bundled detector");
            AddFile(Path.Combine(bundled, "training.json"), "bundled detector metadata");
        }
        else
        {
            foreach (var artifact in activeModels)
            {
                var classes = artifact.TrainedClassIdentifiers?.Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>();
                AddFile(artifact.ModelPath, artifact.ClassIdentifier + "\n" + string.Join("\n", classes));
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void AddFile(string file, string identity)
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(file);
            hash.AppendData(Encoding.UTF8.GetBytes(identity + "\n"));
            hash.AppendData(SHA256.HashData(stream));
        }
    }
}
