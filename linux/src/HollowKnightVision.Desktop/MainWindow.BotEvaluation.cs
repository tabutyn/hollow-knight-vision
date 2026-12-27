using System.Diagnostics;
using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private string BotEvaluationRoot => Path.Combine(BotRoot, "evaluations");
    private Task botEvaluationWrites = Task.CompletedTask;
    private bool closeAfterBotEvaluation;
    private bool openingBotEvaluations;
    private string? lastEvaluationPath;
    private double lastEvaluationStoppedAt = double.NegativeInfinity;

    private void FinishBotEvaluation(BotEvaluationRecorder evaluation, double stoppedAt, string reason)
    {
        var write = SaveBotEvaluationAsync(evaluation, stoppedAt, reason);
        botEvaluationWrites = botEvaluationWrites.IsCompleted ? write : Task.WhenAll(botEvaluationWrites, write);
    }

    private async Task SaveBotEvaluationAsync(BotEvaluationRecorder evaluation, double stoppedAt, string reason)
    {
        try
        {
            if (await evaluation.FinishAsync(stoppedAt, reason) is not { } path || stoppedAt < lastEvaluationStoppedAt) return;
            lastEvaluationPath = path;
            lastEvaluationStoppedAt = stoppedAt;
            if (!closed && workspace == Workspace.Controls && botRun is null && thinkingControl is null)
                SetStatus($"Saved bot evaluation to {path}");
        }
        catch (Exception error)
        {
            if (!closed) SetStatus($"Could not save the bot evaluation. {error.Message}");
        }
    }

    private bool FinishBotEvaluationsBeforeClose()
    {
        if (botEvaluationWrites.IsCompleted) return false;
        if (!closeAfterBotEvaluation)
        {
            closeAfterBotEvaluation = true;
            _ = CloseAfterBotEvaluationAsync();
        }
        return true;
    }

    private async Task CloseAfterBotEvaluationAsync()
    {
        await botEvaluationWrites;
        closeAfterBotEvaluation = false;
        Close();
    }

    private async void OpenBotEvaluations(object? sender, RoutedEventArgs args)
    {
        if (openingBotEvaluations) return;
        openingBotEvaluations = true;
        try
        {
            var archives = await Task.Run(() => BotEvaluationArchive.Library(BotEvaluationRoot));
            if (closed) return;
            var browser = new BotEvaluationsWindow(archives, ShowEvaluationFolder);
            var evaluation = await browser.ShowDialog<BotEvaluationArchive?>(this);
            if (closed || evaluation is null) return;
            await new BotClipReviewWindow(evaluation.Folder, evaluation.Manifest, pathStore.RootDirectory, evaluation).ShowDialog(this);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SetStatus($"Could not open evaluations. {error.Message}");
        }
        finally { openingBotEvaluations = false; }
    }

    private void ShowEvaluationFolder()
    {
        var folder = Directory.CreateDirectory(BotEvaluationRoot).FullName;
        using var process = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }
}
