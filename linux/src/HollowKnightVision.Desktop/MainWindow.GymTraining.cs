using Avalonia.Interactivity;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private GymTrainingWindow? gymTrainingWindow;
    private bool closeAfterGymTraining;

    private async void OpenGymTraining(object? sender, RoutedEventArgs args)
    {
        if (gymTrainingWindow is not null) return;
        if (!BotSettingsAvailable || training is not null || launchingGame || recordingChanging || replayChanging
            || gameControls?.IsRecording == true || BotDemonstrationBusy || botRun is not null || thinkingControl is not null
            || playerOpsBusy || profileAtlasChanging || gameplayRecorder is not null || atlasOperation is not null || gameplayOperation is not null)
        {
            SetStatus("Finish the current training or game operation before opening Gym.");
            return;
        }

        try
        {
            var window = new GymTrainingWindow(SelectedTrainingDomain, SelectedTrainingState?.Checkpoints.Versions ?? [],
                options.GamePath, options.Standalone, options.SupportRoot, options.HostExecutable,
                TrainingPython("bot"), Path.Combine(packageRoot, "training", "BotPython", "train_hacker_gym.py"));
            gymTrainingWindow = window;
            await window.ShowDialog(this);
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally
        {
            gymTrainingWindow = null;
            if (closeAfterGymTraining)
            {
                closeAfterGymTraining = false;
                if (!closed) Close();
            }
            else if (!closed) await RefreshBotTrainingAsync();
        }
    }
}
