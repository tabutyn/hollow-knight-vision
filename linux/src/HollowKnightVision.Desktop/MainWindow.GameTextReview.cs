using System.Text.Json;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private readonly LocalThinkingClient localThinking = new();
    private readonly LinuxOllamaSession ollama = new();
    private GameTextReviewSession gameTextReview = null!;
    private GameTextReviewOptions gameTextReviewOptions = new();
    private CancellationTokenSource? gameTextReviewCancellation;
    private CancellationTokenSource? gameTextModelLoad;
    private Task? gameTextReviewTask;
    private string? gameTextReviewStatus;
    private string GameTextReviewPreference => Path.Combine(options.SupportRoot, "game-text-review-v1.json");

    private void InitializeGameTextReview()
    {
        gameTextReview = new(gameTextReader, localThinking, reviewSavedText: true);
        Try(() =>
        {
            if (File.Exists(GameTextReviewPreference))
                gameTextReviewOptions = JsonSerializer.Deserialize<GameTextReviewOptions>(
                    File.ReadAllBytes(GameTextReviewPreference)) ?? new();
        });
        Opened += (_, _) => StartGameTextReview();
    }

    private void SelectGameTextProfile(SaveProfileAtlas? profile)
    {
        if (gameTextReader.Profile == profile) return;
        gameTextReviewCancellation?.Cancel();
        gameTextReader.SelectProfile(profile);
        StartGameTextReview();
    }

    private void SetGameTextGoal(string goal)
    {
        Try(() => gameTextReader.SetGoal(goal));
        PresentGameText();
    }

    private void SetGameTextReviewOptions(GameTextReviewOptions options)
    {
        if (gameTextReviewOptions == options) return;
        gameTextReviewOptions = options;
        gameTextReviewCancellation?.Cancel();
        gameTextReviewStatus = null;
        Try(() =>
        {
            Directory.CreateDirectory(this.options.SupportRoot);
            File.WriteAllBytes(GameTextReviewPreference, JsonSerializer.SerializeToUtf8Bytes(options));
        });
        PresentGameText();
        StartGameTextReview();
    }

    private void StartGameTextReview()
    {
        if (closed || factoryResetRequested || !gameTextReviewOptions.Enabled || gameTextModelLoad is not null
            || thinkingRequest is not null || gameTextReviewCancellation is not null)
            return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(textLifetime.Token);
        gameTextReviewCancellation = cancellation;
        gameTextReviewTask = RunGameTextReviewAsync(gameTextReviewOptions, cancellation);
    }

    private async Task RunGameTextReviewAsync(GameTextReviewOptions options, CancellationTokenSource cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var delay = await gameTextReview.ReviewAsync(options, ReportGameTextReview, cancellation.Token);
                await Task.Delay(delay, cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { ReportGameTextReview(error.GetBaseException().Message); }
        finally
        {
            var restart = cancellation.IsCancellationRequested;
            gameTextReviewCancellation = null;
            cancellation.Dispose();
            if (restart && !closed) Dispatcher.UIThread.Post(StartGameTextReview);
        }
    }

    private void ReportGameTextReview(string? status)
    {
        if (closed) return;
        gameTextReviewStatus = status;
        PresentGameText();
    }

    private async void ToggleGameTextModel()
    {
        if (thinkingRequest is not null)
        {
            ReportGameTextReview("Wait for the current Thinking request to finish.");
            return;
        }
        if (gameTextModelLoad is { } running)
        {
            running.Cancel();
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(textLifetime.Token);
        gameTextModelLoad = cancellation;
        gameTextReviewCancellation?.Cancel();
        var selection = gameTextReviewOptions;
        ReportGameTextReview($"Loading {selection.PreferredModel.Title} on local Ollama…");
        try
        {
            if (gameTextReviewTask is { } previous) await previous;
            cancellation.Token.ThrowIfCancellationRequested();
            if (!selection.UseCompatibilityService || selection.PreferredModel != LocalThinkingModel.Llama)
                await ollama.EnsureRunningAsync(cancellation.Token);
            var resident = await localThinking.LoadForThinkingAsync(
                selection.PreferredModel, selection.UseCompatibilityService, cancellation.Token);
            ReportGameTextReview($"{resident.Model.Title} is loaded.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { ReportGameTextReview("Model load cancelled."); }
        catch (Exception error)
        { ReportGameTextReview($"Could not load the model. {error.GetBaseException().Message}"); }
        finally
        {
            gameTextModelLoad = null;
            if (!closed)
            {
                PresentGameText();
                StartGameTextReview();
            }
        }
    }
}
