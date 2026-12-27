using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private bool confirmingLibraryReset;
    private bool libraryResetBusy;
    private bool factoryResetRequested;

    private bool CanResetLibrary(bool stencilsOnly)
    {
        if (closed || confirmingLibraryReset || libraryResetBusy || factoryResetRequested) return false;
        if (!MayReplaceEditor()) return false;
        if (training is not null || botTraining is not null || changingBotCheckpoint || deletingBotClip
            || transferringLibrary || launchingGame || trialCheckpointCancellation is not null
            || thinkingRequest is not null || gameTextModelLoad is not null)
        {
            SetStatus("Finish the current training or library operation first.");
            return false;
        }
        if (stencilsOnly && (gameplayMapping || atlasLive || gameplayOperation is not null || atlasOperation is not null
            || profileAtlasChanging || playerOpsBusy || botRun is not null || BotDemonstrationBusy || replayChanging
            || gameControls?.IsRecording == true || thinkingControl is not null))
        {
            SetStatus("Stop live mapping, recording, or bot control before resetting stencils.");
            return false;
        }
        return true;
    }

    private async Task ResetStencilsAsync(StencilSetupWindow window)
    {
        if (!CanResetLibrary(stencilsOnly: true))
        {
            if (Status.Text is { } reason) window.SetReceipt(reason);
            return;
        }
        var confirmed = await ConfirmVisionResetAsync(window, "Reset Stencils",
            "Archive the menu references, Gameplay HUD reference, and local stencil calibration so you can capture replacements.",
            "Reset stencils");
        if (!confirmed || !ReferenceEquals(stencilSetup, window) || !CanResetLibrary(stencilsOnly: true)) return;
        libraryResetBusy = true;
        IsEnabled = window.IsEnabled = false;
        stencilSetupRevision++;
        window.SetLoading(true);
        try
        {
            var backup = await Task.Run(() => VisionLibraryArchive.ResetStencils(options.SupportRoot));
            ResetGameTextCapture();
            if (saved is { } example && VisionLibraryArchive.IsStencilExample(example))
            {
                ResetEditor();
                if (workspace == Workspace.Labels) ShowEditorImage();
            }
            Try(RefreshLibrary);
            var message = backup is null ? "Stencil setup was already empty." : $"Stencil backup saved to {backup}";
            if (ReferenceEquals(stencilSetup, window))
            {
                await RefreshStencilSetupAsync(window);
                window.SetReceipt(message);
            }
            SetStatus(message);
        }
        catch (Exception error)
        {
            if (ReferenceEquals(stencilSetup, window)) window.SetError(error.Message);
            SetStatus(error.Message);
        }
        finally
        {
            IsEnabled = window.IsEnabled = true;
            libraryResetBusy = false;
        }
    }

    private async void RequestFactoryReset(object? sender, RoutedEventArgs args)
    {
        if (!CanResetLibrary(stencilsOnly: false)) return;
        try
        {
            var backupRoot = VisionLibraryArchive.BackupRoot(options.SupportRoot);
            var confirmed = await ConfirmVisionResetAsync(this, "Factory Reset",
                $"Archive this Vision library under {backupRoot} and close Vision. Reopen Vision to start a fresh library.",
                "Archive and close");
            if (!confirmed || !CanResetLibrary(stencilsOnly: false)) return;
            factoryResetRequested = true;
            ResetGameTextCapture();
            IsEnabled = false;
            Close();
        }
        catch (Exception error) { SetStatus(error.Message); }
    }

    private async Task CompleteFactoryResetAsync()
    {
        libraryResetBusy = true;
        var restoreTrialControl = trialControl is not null;
        var completed = false;
        try
        {
            stencilSetup?.Close();
            stencilDiagnostics?.Close();
            gameTextWindow?.Close();
            thinkingWindow?.Close();
            gameTextReviewCancellation?.Cancel();
            if (gameTextReviewTask is { } review) await review;
            if (trialControl is { } listener)
            {
                trialControl = null;
                await listener.DisposeAsync();
            }
            var backup = await Task.Run(() => VisionLibraryArchive.FactoryReset(options.SupportRoot));
            completed = true;
            IsEnabled = true;
            await ShowLibraryDialogAsync(this, "Factory Reset",
                backup is null ? "The Vision library was already empty." : $"Vision library backup saved to {backup}",
                "Close Vision", confirm: false);
        }
        catch (Exception error) { SetStatus(error.Message); }
        finally
        {
            IsEnabled = true;
            factoryResetRequested = false;
            libraryResetBusy = false;
        }
        if (completed) Close();
        else
        {
            if (restoreTrialControl && trialControl is null) StartTrialControl();
            StartGameTextReview();
        }
    }

    private async Task<bool> ConfirmVisionResetAsync(Window owner, string title, string message, string button)
    {
        confirmingLibraryReset = true;
        try { return await ShowLibraryDialogAsync(owner, title, message, button, confirm: true); }
        finally { confirmingLibraryReset = false; }
    }

    internal static Task<bool> ShowLibraryDialogAsync(Window owner, string title, string message,
        string button, bool confirm)
    {
        var proceed = new Button { Content = button };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right
        };
        var dialog = new Window
        {
            Title = title, Width = 510, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 14,
                Children = { new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, buttons }
            }
        };
        if (confirm)
        {
            var cancel = new Button { Content = "Cancel", IsCancel = true };
            cancel.Click += (_, _) => dialog.Close(false);
            buttons.Children.Add(cancel);
        }
        buttons.Children.Add(proceed);
        proceed.Click += (_, _) => dialog.Close(true);
        return dialog.ShowDialog<bool>(owner);
    }
}
