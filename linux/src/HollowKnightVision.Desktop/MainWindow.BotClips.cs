using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed record BotClipItem(string Folder, BotCaptureManifest Manifest)
    {
        public override string ToString() =>
            $"{Manifest.CreatedAt.LocalDateTime:g} · {Manifest.Duration:F1} s · {Manifest.UsableObservationCount:N0} usable observations";
    }

    private bool reviewingBotClip;
    private bool deletingBotClip;

    private bool CanDeleteBotClip => BotSettingsAvailable && training is null && !reviewingBotClip && !BotDemonstrationBusy
        && !replayChanging && !recordingChanging && !controlsChanging && gameControls?.IsRecording != true;

    private void BotClipSelected(object? sender, Avalonia.Controls.SelectionChangedEventArgs args)
    {
        if (BotClipDeletionPrompt is not null) BotClipDeletionPrompt.IsVisible = false;
        UpdateBotClipUi();
    }

    private void UpdateBotClipUi()
    {
        if (ReviewBotClipButton is null || DeleteBotClipButton is null) return;
        var selected = BotDemos.SelectedItem is BotClipItem;
        ReviewBotClipButton.IsEnabled = selected && !closed && !transferringLibrary && !reviewingBotClip && !deletingBotClip;
        DeleteBotClipButton.IsEnabled = selected && CanDeleteBotClip;
        if (!DeleteBotClipButton.IsEnabled) BotClipDeletionPrompt.IsVisible = false;
    }

    private async void ReviewBotClip(object? sender, RoutedEventArgs args)
    {
        if (!ReviewBotClipButton.IsEnabled || BotDemos.SelectedItem is not BotClipItem clip) return;
        reviewingBotClip = true;
        UpdateBotClipUi();
        try
        {
            await new BotClipReviewWindow(clip.Folder, clip.Manifest, pathStore.RootDirectory).ShowDialog(this);
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally
        {
            reviewingBotClip = false;
            if (!closed) UpdateBotClipUi();
        }
    }

    private void RequestBotClipDeletion(object? sender, RoutedEventArgs args)
    {
        if (CanDeleteBotClip && BotDemos.SelectedItem is BotClipItem)
            BotClipDeletionPrompt.IsVisible = true;
    }

    private void CancelBotClipDeletion(object? sender, RoutedEventArgs args) => BotClipDeletionPrompt.IsVisible = false;

    private async void DeleteBotClip(object? sender, RoutedEventArgs args)
    {
        if (!BotClipDeletionPrompt.IsVisible || !CanDeleteBotClip || BotDemos.SelectedItem is not BotClipItem clip) return;
        deletingBotClip = true;
        IsEnabled = false;
        UpdateBotTrainingUi();
        try
        {
            await Task.Run(() => BotClipDeletion.Delete(BotDemoRoot, pathStore.RootDirectory, clip.Manifest));
            SetStatus("Deleted the demonstration.");
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            deletingBotClip = false;
            IsEnabled = true;
            Try(() => RefreshPaths());
            await RefreshBotTrainingAsync();
        }
    }
}
