using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private LabelingReviewExample[] reviewFrames = [];
    private int reviewIndex;

    private void RefreshModels(object? sender, RoutedEventArgs args) => Try(UpdateModels);

    private void UpdateModels()
    {
        var selected = (Candidates.SelectedItem as RunItem)?.Candidate.Id;
        models.Refresh();
        var candidates = models.Candidates.Where(item => item.Summary.ModelFormat == "onnx")
            .Reverse().Select(item => new RunItem(item)).ToArray();
        Candidates.ItemsSource = candidates;
        Candidates.SelectedItem = candidates.FirstOrDefault(item => item.Candidate.Id == selected) ?? candidates.FirstOrDefault();
        var count = LabelingTrainingNotificationPolicy.CountExamples(store.Load(), models.Latest());
        ModelDetails.Text = $"Active model  {models.ActiveVersionName()}\nUntrained gameplay frames  {count}";
    }

    private void ReloadDetector(object? sender, RoutedEventArgs args) => ResetDetector();

    private void ResetDetector()
    {
        detectorGeneration++;
        lock (detectorGate)
        {
            detector?.Dispose();
            detector = null;
            detectorLoaded = false;
        }
        submitted = null;
        shown = null;
        detectorIssue = "";
        SetStatus("The next detector preview will use the active model.");
    }

    private void CandidateSelected(object? sender, SelectionChangedEventArgs args)
    {
        var item = Candidates.SelectedItem as RunItem;
        ActivateButton.IsEnabled = item is not null && !DetectorSelectionBusy;
        if (item is null)
        {
            reviewFrames = [];
            CandidateDetails.Text = "No completed ONNX runs.";
            ShowReviewFrame();
            return;
        }
        var summary = item.Candidate.Summary;
        var accuracy = summary.ValidationMetrics?.MeanAveragePrecisionAt50PercentIOU;
        CandidateDetails.Text = $"{(summary.TrainedClassIdentifiers ?? summary.ClassIdentifiers)?.Length ?? 0} trained classes\n"
            + (accuracy is { } map ? $"Validation mAP50  {map:P1}" : "No held-out validation score");
        reviewFrames = item.Candidate.PredictionReview?.Examples
            .OrderByDescending(example => example.Split.Equals("validation", StringComparison.OrdinalIgnoreCase))
            .ToArray() ?? [];
        reviewIndex = 0;
        Try(ShowReviewFrame);
    }

    private void PreviousReview(object? sender, RoutedEventArgs args)
    {
        if (reviewIndex > 0) reviewIndex--;
        Try(ShowReviewFrame);
    }

    private void NextReview(object? sender, RoutedEventArgs args)
    {
        if (reviewIndex + 1 < reviewFrames.Length) reviewIndex++;
        Try(ShowReviewFrame);
    }

    private void ShowReviewFrame()
    {
        BackReviewButton.IsEnabled = reviewIndex > 0;
        NextReviewButton.IsEnabled = reviewIndex + 1 < reviewFrames.Length;
        ReviewCount.Text = reviewFrames.Length == 0 ? "No recorded predictions" : $"{reviewIndex + 1} / {reviewFrames.Length}";
        if (workspace != Workspace.Models) return;
        Viewport.ReleaseImage();
        Viewport.ShowReferences = true;
        if (reviewFrames.Length == 0 || Candidates.SelectedItem is not RunItem selected)
        {
            EmptyViewport.Text = "No review image available";
            EmptyViewport.IsVisible = true;
            return;
        }
        var frame = reviewFrames[reviewIndex];
        EmptyViewport.Text = "The review image is missing from this library";
        EmptyViewport.IsVisible = true;
        var path = DetectorReviewImage(selected.Candidate, frame);
        if (path is null) return;
        Viewport.OpenImage(path);
        Viewport.SetAnnotations(frame.Human.Select(item => new LabelingExampleAnnotation(Guid.NewGuid(),
            item.Label, item.X, item.Y, item.Width, item.Height)).ToArray());
        Viewport.SetDetections(frame.Predictions.Select(item => new ObjectDetection(item.Label,
            new NormalizedBox(item.X, item.Y, item.Width, item.Height), (float)item.Confidence)).ToArray());
        EmptyViewport.IsVisible = false;
        ReviewCount.Text += $" · {frame.Split.ToLowerInvariant()}";
    }

    internal static string? DetectorReviewImage(LabelingModelCandidate candidate, LabelingReviewExample frame)
    {
        var split = frame.Split.ToLowerInvariant();
        var name = frame.ImageFilename;
        if (split is not ("training" or "validation") || string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name
            || name is "." or "..") return null;
        var path = Path.Combine(candidate.DatasetDirectory, split, name);
        return File.Exists(path) ? path : null;
    }

    private void ActivateModel(object? sender, RoutedEventArgs args)
    {
        if (Candidates.SelectedItem is not RunItem item) return;
        if (DetectorSelectionBusy)
        {
            SetStatus("Finish the current training, recording, or transfer before switching detectors.");
            return;
        }
        Try(() =>
        {
            if (modelVersions.RestorePoints(item.Candidate.Summary.ClassIdentifier)
                .FirstOrDefault(point => point.SourceRunIdentifier == item.Candidate.Id) is { } savedVersion)
            {
                SwitchDetectorVersion(savedVersion.ClassIdentifier, savedVersion);
                return;
            }
            using var validation = new OnnxObjectDetector(item.Candidate.RunDirectory);
            if (validation.TrainedClassIdentifiers.Count == 0)
                throw new InvalidDataException("This run has no detector classes available for inference.");
            models.Promote(item.Candidate);
            ResetDetector();
            UpdateModels();
            SetStatus($"Activated detector {models.ActiveVersionName()}.");
        });
    }

    private LabelingDatasetSnapshot CreateDataset()
    {
        var examples = store.LoadTrainingExamplesInContext("game");
        return new LabelingDatasetExporter(datasetsRoot)
            .ExportSharedModel(LabelingSharedModelPolicy.ClassIdentifiers(CustomClasses()), examples);
    }

    private async void ExportDataset(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            SetStatus("Exporting the saved gameplay annotations…");
            var snapshot = await Task.Run(CreateDataset);
            SetStatus($"Exported {snapshot.Manifest.Items.Count} frames to {snapshot.DirectoryPath}");
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally { button.IsEnabled = true; }
    }

    private async void TrainDetector(object? sender, RoutedEventArgs args)
    {
        if (botTraining is not null || transferringLibrary)
        {
            SetStatus("Wait for the current training or transfer to finish.");
            return;
        }
        if (training is not null)
        {
            training.Cancel();
            return;
        }
        using var cancellation = new CancellationTokenSource();
        training = cancellation;
        UpdateBotTrainingUi();
        TrainButton.Content = "Cancel training";
        ActivateButton.IsEnabled = false;
        try
        {
            var python = TrainingPython("detector");
            var trainer = Path.Combine(packageRoot, "training", "TrainingPython", "hkv_incremental_trainer.py");
            if (!File.Exists(python) || !File.Exists(trainer))
                throw new FileNotFoundException("The Linux detector trainer is missing. Run training/setup-training.sh detector from the installed package.");
            models.Refresh();
            var checkpoint = models.TrainingCheckpointPath();
            if (checkpoint is null && modelVersions.ActiveSelection(LabelingSharedModelPolicy.ModelIdentifier) is { } activeVersion)
                throw new InvalidOperationException($"Detector v{activeVersion}.0 has no training checkpoint. "
                    + "Select a trainable version or Default in Models → Versions.");
            SetStatus("Preparing detector training data…");
            var snapshot = await Task.Run(CreateDataset);
            cancellation.Token.ThrowIfCancellationRequested();
            var run = Path.Combine(runsRoot, Guid.NewGuid().ToString("D"));
            var configuration = LabelingTrainingConfiguration.ForModel(LabelingSharedModelPolicy.ModelIdentifier);
            var start = new ProcessStartInfo(python)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var value in new[] { "-u", trainer, "--dataset", snapshot.DirectoryPath, "--output", run,
                         "--device", "cpu", "--export-format", "onnx", "--iterations",
                         configuration.MaximumIterations.ToString(CultureInfo.InvariantCulture), "--grid-size",
                         configuration.GridSize.ToString(CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(value);
            if (checkpoint is not null)
            {
                start.ArgumentList.Add("--base-checkpoint");
                start.ArgumentList.Add(checkpoint);
            }
            SetStatus("Training the object detector on CPU…");
            await Task.Run(() => RunTrainingAsync(start, cancellation.Token));
            UpdateModels();
            SetStatus("Detector training finished. The new run is available for review.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { SetStatus("Detector training cancelled."); }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            training = null;
            UpdateBotTrainingUi();
            TrainButton.Content = "Train detector";
            ActivateButton.IsEnabled = Candidates.SelectedItem is not null && !DetectorSelectionBusy;
        }
    }

    private async Task RunTrainingAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start the detector trainer.");
        using var stop = cancellationToken.Register(() => CaptureProcess.Terminate(process));
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            if (TrainingProgressUpdate.Parse(line) is { } progress)
                Dispatcher.UIThread.Post(() => { if (!closed && training is not null) SetStatus(progress); });
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var details = (await error.ConfigureAwait(false)).Trim();
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(details.Length > 0 ? details.Split('\n').Last()
                : $"The trainer exited with code {process.ExitCode}.");
    }
}
