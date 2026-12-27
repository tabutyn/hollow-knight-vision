using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private bool detectorVersionsOpen;
    private bool DetectorSelectionBusy => training is not null || botTraining is not null || transferringLibrary
        || botRun is not null || BotDemonstrationBusy || gameplayRecorder is not null
        || atlasOperation is not null || gameplayOperation is not null;

    private async void ShowDetectorVersions(object? sender, RoutedEventArgs args)
    {
        if (detectorVersionsOpen || transferringLibrary) return;
        detectorVersionsOpen = true;
        try { await new DetectorVersionsWindow(modelVersions, LabelName, SwitchDetectorVersion).ShowDialog(this); }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally { detectorVersionsOpen = false; }
    }

    private void SwitchDetectorVersion(string identifier, LabelingModelRestorePoint? point)
    {
        if (DetectorSelectionBusy)
            throw new InvalidOperationException("Finish the current training, recording, or transfer before switching detectors.");
        if (point is { } stored)
        {
            var artifact = modelVersions.RestoreArtifact(identifier, stored.Version.Major);
            if (artifact.SourceRunIdentifier != stored.SourceRunIdentifier)
                throw new InvalidOperationException("This detector version changed on disk. Reopen the version picker.");
            using var detector = new OnnxObjectDetector(Path.GetDirectoryName(artifact.ModelPath)!, artifact.Version,
                artifact.TrainedClassIdentifiers, artifact.SourceRunIdentifier);
            if (!string.Equals(detector.ModelPath, artifact.ModelPath, StringComparison.Ordinal)
                || detector.TrainedClassIdentifiers.Count == 0)
                throw new InvalidDataException("This saved version has no usable ONNX detector.");
        }

        modelVersions.Activate(identifier, point?.Version.Major);
        ResetDetector();
        Try(UpdateModels);
        var name = identifier == LabelingSharedModelPolicy.ModelIdentifier
            ? LabelingSharedModelPolicy.ModelName : LabelName(identifier);
        SetStatus($"{name} is now set to {point?.Version.DisplayName ?? "Default"}.");
    }
}
