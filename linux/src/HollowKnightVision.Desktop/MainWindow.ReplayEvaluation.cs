using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private static readonly JsonSerializerOptions ReplayReportJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private LiveReplayEvaluation? replayEvaluation;
    private Task? liveReplayJob;
    private bool replayFailFast;
    private string? replayReport;

    private void ChooseReplayEvaluation(object? sender, RoutedEventArgs args)
    {
        if (replayChanging) return;
        replayFailFast = ReferenceEquals(sender, ReplayFailFastItem);
        ReplayFullTraceItem.IsChecked = !replayFailFast;
        ReplayFailFastItem.IsChecked = replayFailFast;
    }

    private void OpenReplayReport(object? sender, RoutedEventArgs args)
    {
        if (replayReport is not { } report || !File.Exists(report)) return;
        Try(() =>
        {
            using var process = Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { report } });
        });
    }

    private async void ChooseReplayBatch(object? sender, RoutedEventArgs args)
    {
        if (!ReplayBatchItem.IsEnabled || replayChanging) return;
        var count = new TextBox { Text = "3" };
        AutomationProperties.SetName(count, "Replay runs");
        var start = new Button { Content = "Start batch", IsDefault = true, Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window
        {
            Title = "Replay batch", Width = 320, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "Replay runs (1–100)" },
                    count,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8, Children = { cancel, start }
                    }
                }
            }
        };
        count.TextChanged += (_, _) => start.IsEnabled = int.TryParse(count.Text, out var runs) && runs is >= 1 and <= 100;
        dialog.Opened += (_, _) => { count.Focus(); count.SelectAll(); };
        start.Click += (_, _) =>
        {
            if (int.TryParse(count.Text, out var runs) && runs is >= 1 and <= 100) dialog.Close(runs);
        };
        cancel.Click += (_, _) => dialog.Close();
        if (await dialog.ShowDialog<int?>(this) is { } requested) await StartLiveReplayAsync(requested);
    }

    private async Task RunLiveReplayAsync(WindowsGameControlForwarder active, DesktopCaptureSample captureStart,
        string selectedPath, bool failFast, int? batchRuns, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var path = await Task.Run(() => pathStore.Load(selectedPath), token);
        token.ThrowIfCancellationRequested();
        var runs = batchRuns ?? 1;
        var batch = batchRuns is not null;
        if (path.StartCheckpoint is null && (batch || failFast))
            throw new InvalidOperationException(batch ? "Replay batches need a recording with a start checkpoint."
                : "Stopping on tracking divergence needs a recording with a start checkpoint.");
        if (batch && path.Duration * runs > TimeSpan.FromHours(24).TotalSeconds)
            throw new InvalidOperationException("Total replay duration exceeds 24 hours.");
        var directory = Path.Combine(options.SupportRoot, LiveReplayEvaluation.LibraryDirectoryName, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!batch)
        {
            var (result, output) = await RunLiveReplayIterationAsync(active, captureStart, path, selectedPath, directory,
                1, batchRuns, failFast, cancellation);
            replayReport = Path.Combine(directory, "evaluation.json");
            RefreshPaths(output);
            SetStatus(ReplayOutcome(result, output));
            return;
        }

        var reports = new List<ReplayBatchRun>(runs);
        var attempted = 0;
        string? lastOutput = null;
        string? interruption = null;
        var batchReport = Path.Combine(directory, "batch.json");
        try
        {
            for (var iteration = 1; iteration <= runs && !token.IsCancellationRequested; iteration++)
            {
                attempted++;
                await SaveBatchReportAsync("running");
                var runDirectory = Path.Combine(directory, $"run-{iteration:D3}");
                var (result, output) = await RunLiveReplayIterationAsync(active, captureStart, path, selectedPath, runDirectory,
                    iteration, batchRuns, failFast, cancellation);
                lastOutput = output ?? lastOutput;
                reports.Add(new(iteration, Path.GetRelativePath(directory, Path.Combine(runDirectory, "evaluation.json")),
                    result.Status, result.Completed, result.Failure));
                if (!result.Completed || result.Failure is not null)
                {
                    interruption = ReplayOutcome(result, output);
                    break;
                }
            }
        }
        catch (Exception error) { interruption = error.Message; }

        var completed = reports.Count(run => run.Completed);
        var diverged = reports.Count(run => run.Status == "diverged");
        var insufficient = reports.Count(run => run.Status == "insufficient-evidence");
        var finished = completed == runs && interruption is null;
        await SaveBatchReportAsync(finished ? "finished" : "stopped");
        replayReport = batchReport;
        RefreshPaths(lastOutput);
        SetStatus(finished
            ? $"Replay batch finished. {completed} completed, {diverged} diverged, {insufficient} with insufficient evidence."
            : $"Replay batch stopped after {completed} of {runs} completed. {interruption}".TrimEnd());

        Task SaveBatchReportAsync(string status) => WriteReplayReportAsync(batchReport, new
        {
            sourcePath = selectedPath,
            sourcePathId = path.Id,
            mode = failFast ? "fail-fast" : "full-trace",
            status,
            requestedRuns = runs,
            attemptedRuns = attempted,
            completedRuns = reports.Count(run => run.Completed),
            divergedRuns = reports.Count(run => run.Status == "diverged"),
            insufficientEvidenceRuns = reports.Count(run => run.Status == "insufficient-evidence"),
            interruption,
            runs = reports
        });
    }

    private sealed record ReplayBatchRun(int Iteration, string Report, string Status, bool Completed, string? Failure);

    private async Task<(LiveReplayEvaluation.Result Result, string? Output)> RunLiveReplayIterationAsync(
        WindowsGameControlForwarder active, DesktopCaptureSample captureStart, RecordedInputPath path,
        string selectedPath, string directory, int iteration, int? batchRuns, bool failFast, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var prefix = batchRuns is { } runs ? $"Run {iteration} of {runs}. " : "";
        SetStatus($"{prefix}Preparing the selected input replay…");
        var models = await Task.Run(modelVersions.ActiveModelArtifacts, token);
        var game = ProcessExecutable(captureStart.Target.ProcessId);
        var inputs = await Task.Run(() => ReplayProvenance.Fingerprint(options, game, models, token), token);
        using var detector = await Task.Run(() => CreateDetector(models), token);
        Directory.CreateDirectory(directory);
        var reportPath = Path.Combine(directory, "evaluation.json");
        var evaluation = new LiveReplayEvaluation(active, captureStart, failFast, cancellation);
        Volatile.Write(ref replayEvaluation, evaluation);
        RecordedInputPath? recording = null;
        var completed = false;
        string? failure = null;
        try
        {
            await active.ReplayPathAsync(path, iteration, restoreCheckpoint: path.StartCheckpoint is not null,
                saveRecording: value => recording = value, cancellationToken: token, prepare: PrepareAsync,
                beginEvaluation: timestamp =>
                {
                    evaluation.Begin(timestamp);
                    PostStatus($"Replaying {path.Duration:F1} seconds of recorded input.");
                },
                evaluationMode: evaluation.Mode, visualArchiveRoot: pathStore.RootDirectory);
            completed = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { failure = error.Message; }
        finally
        {
            Volatile.Write(ref replayEvaluation, null);
            atlasLastCapture = ControlClock();
            gameplayGeneration++;
            lastGameplayFrame = null;
        }
        var result = await evaluation.CompleteAsync(completed, failure);
        if (options.GroundAudits is { } audits) await audits.DrainAsync();
        var after = inputs is not null && result.Completed
            ? await Task.Run(() => ReplayProvenance.Fingerprint(options, game, models, CancellationToken.None))
            : inputs;
        var comparisonIssue = inputs is null || after is null ? "Replay inputs could not be verified."
            : inputs != after ? "Replay inputs changed during the run." : null;
        string? output = null;
        if (recording is not null)
        {
            var metadata = new Dictionary<string, string>(recording.RuntimeMetadata ?? new Dictionary<string, string>())
            {
                ["replayEvaluationStatus"] = result.Status,
                ["replayEvaluationReport"] = Path.GetRelativePath(options.SupportRoot, reportPath),
                ["replayCompleted"] = result.Completed && result.Failure is null ? "true" : "false"
            };
            if (inputs is not null) metadata["replayInputsSHA256"] = inputs;
            if (comparisonIssue is not null) metadata["replayComparisonIssue"] = comparisonIssue;
            if (options.GroundAudits?.RecordsPngFrames == true) metadata["pngGroundAudit"] = "true";
            if (options.GroundAudits?.RecordsRawFrames == true && path.StartCheckpoint is not null)
                metadata["rawGroundAudit"] = "true";
            if (result.Divergence is { } first) metadata["firstDivergence"] = JsonSerializer.Serialize(first);
            var trace = new RecordedInputPath(recording.SchemaVersion, recording.Id, recording.CreatedAt, recording.Duration,
                recording.SourcePathId, recording.ReplayIteration, recording.StartCheckpoint, recording.Events,
                recording.TrackingSamples, recording.GroundTruthSamples, recording.CoarseMotionSamples, recording.LowResolutionFrames,
                recording.LoopClosures, metadata, recording.VisualFrameArchive);
            output = pathStore.Save(trace);
        }
        await WriteReplayReportAsync(reportPath, new
        {
            sourcePath = selectedPath,
            iteration,
            output,
            result.Mode,
            result.Status,
            result.Completed,
            result.Failure,
            result.Divergence,
            result.MatchedSamples,
            result.EvaluatedSamples,
            result.MaximumErrorPixels,
            build = options.BuildInfo,
            replayInputsSHA256 = inputs,
            comparisonIssue,
            visualFrameArchive = recording?.VisualFrameArchive
        });
        return (result, output);

        async Task PrepareAsync(bool restored, CancellationToken stop)
        {
            if (!restored) return;
            if (path.StartCheckpoint is { } checkpoint)
            {
                await UseWorldAsync("settling", stop);
                await evaluation.WaitUntilReadyAsync(checkpoint, waiting => PostStatus($"Settling replay. Waiting for {waiting}."), stop);
            }
            await UseWorldAsync("run", stop);
            if (path.StartCheckpoint is { } start)
                await evaluation.WaitUntilReadyAsync(start, waiting => PostStatus($"Preparing replay. Waiting for {waiting}."), stop);
        }

        async Task UseWorldAsync(string name, CancellationToken stop)
        {
            var world = await Task.Run(() => CreateGameplayMap(Path.Combine(directory, name),
                frame => detector.Detect(frame)), stop);
            evaluation.UseWorld(world, ControlClock());
        }

        void PostStatus(string status) => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(replayEvaluation, evaluation)) SetStatus(prefix + status);
        });
    }

    private static string ReplayOutcome(LiveReplayEvaluation.Result result, string? output) => result switch
    {
        { Failure: { } issue } => $"Replay stopped. {issue}",
        { Divergence: { } first } => $"Replay {(result.Completed ? "finished" : "stopped")} with tracking divergence at {first.Offset:F1}s.",
        { Status: "insufficient-evidence" } => "Replay finished. Too few matched frames to judge tracking.",
        { Completed: true } => "Replay finished. No sustained tracking divergence was measured.",
        _ => output is null ? "Replay stopped before recording began." : "Replay stopped. The partial trace was saved."
    };

    private static async Task WriteReplayReportAsync(string report, object contents)
    {
        var temporaryReport = report + ".tmp";
        await File.WriteAllTextAsync(temporaryReport, JsonSerializer.Serialize(contents, ReplayReportJson));
        File.Move(temporaryReport, report, overwrite: true);
    }
}
