using System.Diagnostics;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private static readonly FilePickerFileType TrainingLibraryType = new("Vision training library")
    {
        Patterns = ["*.hkvtraining"]
    };

    private bool transferringLibrary;

    private string TrainingPython(string trainer)
    {
        var runtime = options.TrainingRuntimeRoot;
        if (trainer == "bot")
        {
            var selection = new DirectoryInfo(Path.Combine(runtime, "bot-active"));
            if (selection.Exists && selection.ResolveLinkTarget(returnFinalTarget: true) is { } selected)
            {
                var interpreter = Path.Combine(selected.FullName, "bin", "python");
                if (File.Exists(interpreter)) return interpreter;
            }
        }
        return Path.Combine(runtime, trainer, "bin", "python");
    }

    private async void ExportLibrary(object? sender, RoutedEventArgs args) => await TransferLibraryAsync(importing: false);
    private async void ExportGymLibrary(object? sender, RoutedEventArgs args) =>
        await TransferLibraryAsync(importing: false, includeGymInputs: true);
    private async void ImportLibrary(object? sender, RoutedEventArgs args) => await TransferLibraryAsync(importing: true);

    private async Task TransferLibraryAsync(bool importing, bool includeGymInputs = false)
    {
        if (transferringLibrary) return;
        if (training is not null || botTraining is not null || changingBotCheckpoint || deletingBotClip || profileAtlasChanging
            || gameControls?.IsRecording == true || replayChanging || recordingChanging || BotDemonstrationBusy
            || botRun is not null || gameplayRecorder is not null || atlasOperation is not null || gameplayOperation is not null)
        {
            SetStatus("Finish training or recording before transferring the library.");
            return;
        }
        if (dirty)
        {
            SetStatus("Save or discard the current labels before transferring the library.");
            return;
        }

        transferringLibrary = true;
        try
        {
            var python = TrainingPython("detector");
            var script = Path.Combine(packageRoot, "training", "TrainingPython", "hkv_library_transfer.py");
            if (!File.Exists(python) || !File.Exists(script))
                throw new FileNotFoundException("The Linux library transfer tools are missing. Run training/setup-training.sh detector from the installed package.");

            using var selected = importing
                ? (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Import training library",
                    FileTypeFilter = [TrainingLibraryType]
                })).SingleOrDefault()
                : await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = includeGymInputs ? "Export training library with Gym inputs" : "Export training library",
                    SuggestedFileName = $"Vision Training {DateTime.Today:yyyy-MM-dd} {Guid.NewGuid().ToString("N")[..8]}.hkvtraining",
                    DefaultExtension = "hkvtraining",
                    FileTypeChoices = [TrainingLibraryType]
                });
            if (selected is null) return;
            var path = selected.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local library file.");
            IsEnabled = false;
            SetStatus(importing ? "Importing training library…" : "Exporting training library…");

            var start = new ProcessStartInfo(python)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[] { script, importing ? "import" : "export", options.SupportRoot, path,
                         "--platform", "windows" })
                start.ArgumentList.Add(argument);
            if (includeGymInputs) start.ArgumentList.Add("--include-gym-inputs");

            using var process = Process.Start(start) ?? throw new IOException("Could not start the library transfer.");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var message = (await output).Trim();
            var failure = (await errors).Trim();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(failure.Length > 0 ? failure : $"Library transfer exited with code {process.ExitCode}.");
            if (importing)
            {
                ReloadImportedAtlasEditing();
                ReloadAtlasWaypoints();
                ResetGameTextCapture();
                ResetEditor();
                RefreshLibrary();
                ResetDetector();
                UpdateModels();
                if (workspace == Workspace.Bot) await RefreshBotTrainingAsync();
            }
            SetStatus(message.Length > 0 ? message : "Training library transfer complete.");
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            IsEnabled = true;
            transferringLibrary = false;
            if (workspace == Workspace.Bot) UpdateBotTrainingUi();
        }
    }
}
