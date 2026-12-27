using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal sealed partial class RecordingReviewWindow
{
    private readonly string recordingPath;
    private readonly string replayRoot;
    private readonly string scorer;
    private readonly ComboBox trackingSchedule = new()
    {
        ItemsSource = new[] { "Recorded vision frames", "All saved frames" }, SelectedIndex = 0
    };
    private readonly Button runTracking = new() { Content = "Replay tracking" };
    private readonly Button openTracking = new() { Content = "Open report…" };
    private readonly Button scoreTracking = new() { Content = "Score replay", IsEnabled = false };
    private readonly Button nextTrackingIssue = new() { Content = "Next tracking issue", IsEnabled = false };
    private readonly TextBlock trackingSummary = new() { TextWrapping = TextWrapping.Wrap, Classes = { "secondary" }, IsVisible = false };
    private readonly TextBlock trackingFrame = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock trackingScore = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly SelectableTextBlock trackingStatus = new()
        { TextWrapping = TextWrapping.Wrap, IsVisible = false, Foreground = Brushes.LightGray };
    private CancellationTokenSource? trackingCancellation;
    private RecordingTrackingReplay? trackingReplay;
    private bool closeAfterTracking;
    private BgraFrame? labelFrameAfterTracking;

    private Control BuildTrackingControls()
    {
        AutomationProperties.SetName(trackingSchedule, "Tracking replay frame schedule");
        runTracking.Click += async (_, _) => await ReplayTrackingAsync();
        openTracking.Click += async (_, _) => await OpenTrackingReportAsync();
        scoreTracking.Click += async (_, _) => await ScoreTrackingAsync();
        nextTrackingIssue.Click += (_, _) =>
        {
            var index = NextTrackingIssue();
            if (index >= 0) timeline.Value = index;
        };
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6,
            Children = { trackingSchedule, runTracking, openTracking, scoreTracking, nextTrackingIssue } };
        return new StackPanel { Spacing = 6, Children = { actions, trackingSummary, trackingScore, trackingFrame, trackingStatus } };
    }

    private async Task ReplayTrackingAsync()
    {
        if (trackingCancellation is { } running)
        {
            running.Cancel();
            return;
        }
        var output = Path.Combine(replayRoot, $"replay-{Guid.NewGuid():N}");
        var options = new VisualProductionReplayOptions(recordingPath, output, FrameLimit: null,
            AllowIncomplete: true, ReplayAllFrames: trackingSchedule.SelectedIndex == 1);
        await RunTrackingActionAsync("Preparing tracking replay…", "Tracking replay cancelled.", async (token, progress) =>
        {
            var result = await Task.Run(() =>
            {
                if (Path.Exists(output)) throw new IOException("The replay output path already exists.");
                try
                {
                    VisualProductionReplay.Run(options, token, progress);
                    return RecordingTrackingReplay.Load(Path.Combine(output, "report.json"), archive, token);
                }
                catch
                {
                    // The uniquely named output directory is only used by this replay.
                    try { if (Directory.Exists(output)) Directory.Delete(output, recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    throw;
                }
            }, token);
            token.ThrowIfCancellationRequested();
            PresentTrackingReplay(result);
        });
    }

    private async Task OpenTrackingReportAsync()
    {
        try
        {
            using var item = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open tracking replay report",
                FileTypeFilter = [new FilePickerFileType("Tracking replay report") { Patterns = ["*.json"] }]
            })).SingleOrDefault();
            if (item is null || closed) return;
            var path = item.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local tracking report.");
            await RunTrackingActionAsync("Opening tracking report…", "Opening the tracking report was cancelled.", async (token, _) =>
            {
                var result = await Task.Run(() => RecordingTrackingReplay.Load(path, archive, token), token);
                token.ThrowIfCancellationRequested();
                PresentTrackingReplay(result);
            });
        }
        catch (Exception error) { if (!closed) SetTrackingStatus(error.Message, error: true); }
    }

    private async Task ScoreTrackingAsync()
    {
        if (trackingReplay is not { } replay) return;
        await RunTrackingActionAsync("Scoring against recorded receiver telemetry…", "Replay scoring cancelled.", async (token, _) =>
        {
            var score = await Task.Run(() => RecordingReplayScore.RunAsync(recordingPath, replay, replayRoot, scorer, token), token);
            trackingScore.Text = score.Summary;
            trackingScore.IsVisible = true;
            SetTrackingStatus($"Score saved to {score.ScorePath}");
        });
    }

    private void PresentTrackingReplay(RecordingTrackingReplay result)
    {
        trackingReplay = result;
        trackingScore.IsVisible = false;
        var report = result.Report;
        var skipped = report.ArchiveFrameCount - report.Frames;
        var schedule = report.FrameSchedule == "allFrames" ? "All saved frames" : "Recorded vision frames";
        trackingSummary.Text = $"{schedule} · {report.Frames:N0} replayed · {skipped:N0} skipped or missing"
            + $" · {report.GroundVerifiedFrames:N0} with verified ground · {report.CommittedFrames:N0} atlas writes";
        trackingSummary.IsVisible = true;
        ShowTrackingFrame();
        SetTrackingStatus($"Report folder {result.DirectoryPath}");
    }

    private async Task RunTrackingActionAsync(string message, string cancelled,
        Func<CancellationToken, IProgress<VisualProductionReplayProgress>, Task> work)
    {
        if (trackingCancellation is not null || closed) return;
        using var cancellation = new CancellationTokenSource();
        trackingCancellation = cancellation;
        runTracking.Content = "Cancel";
        openTracking.IsEnabled = trackingSchedule.IsEnabled = scoreTracking.IsEnabled = false;
        SetTrackingStatus(message);
        var progress = new Progress<VisualProductionReplayProgress>(value =>
        {
            if (!closed && trackingCancellation == cancellation && !cancellation.IsCancellationRequested)
                SetTrackingStatus($"Replayed {value.CompletedFrames:N0} of {value.TotalFrames:N0} frames…");
        });
        try { await work(cancellation.Token, progress); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!closed) SetTrackingStatus(cancelled);
        }
        catch (Exception error) { if (!closed) SetTrackingStatus(error.Message, error: true); }
        finally
        {
            trackingCancellation = null;
            if (!closed)
            {
                runTracking.Content = "Replay tracking";
                openTracking.IsEnabled = trackingSchedule.IsEnabled = true;
                scoreTracking.IsEnabled = trackingReplay is not null;
                if (closeAfterTracking) Close(labelFrameAfterTracking);
            }
        }
    }

    private int NextTrackingIssue() => trackingReplay is null ? -1
        : Array.FindIndex(frames, SelectedIndex + 1, frame =>
            trackingReplay.Frames.TryGetValue(frame.Index, out var sample) && (sample.RequiresWorldRecovery || !sample.AdmitsTracking));

    private void ShowTrackingFrame()
    {
        nextTrackingIssue.IsEnabled = NextTrackingIssue() >= 0;
        trackingFrame.IsVisible = displayed is not null && trackingReplay is not null;
        if (!trackingFrame.IsVisible || trackingReplay is null) return;
        if (!trackingReplay.Frames.TryGetValue(frames[SelectedIndex].Index, out var sample))
        {
            trackingFrame.Text = "This capture was skipped by the replay schedule.";
            return;
        }
        var state = !sample.AdmitsTracking ? "Tracking paused" : sample.RequiresWorldRecovery ? "Recovery needed" : sample.TrackerState;
        var ground = sample.GroundVerified ? $"Ground verified · {sample.InlierCount} inliers" : "Ground unverified";
        var mask = sample.MaskAgeSeconds switch
        {
            null => "No recorded mask",
            0 => "Exact mask",
            var age => $"Mask carried {age:F3} s"
        };
        trackingFrame.Text = $"{state} · {sample.Source} · {ground} · {mask}\n"
            + $"Camera {sample.PublishedCamera.X:F1}, {sample.PublishedCamera.Y:F1}"
            + (sample.SceneCut is not null ? " · Scene cut" : "")
            + (sample.WorldState is null ? "" : $" · Atlas {sample.WorldState}")
            + (string.IsNullOrWhiteSpace(sample.WorldDiagnostic) ? "" : $"\n{sample.WorldDiagnostic}");
    }

    private void SetTrackingStatus(string message, bool error = false)
    {
        trackingStatus.Text = message;
        trackingStatus.IsVisible = true;
        trackingStatus.Foreground = error ? Brushes.LightSalmon : Brushes.LightGray;
    }
}
