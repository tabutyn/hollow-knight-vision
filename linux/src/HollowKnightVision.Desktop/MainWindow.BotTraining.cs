using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed record BotTrainingState(BotTrainingPlan Plan, BotCheckpointCatalog Checkpoints,
        IReadOnlyList<BotClipItem> Clips);

    private sealed record BotCheckpointItem(BotCheckpointVersion Version)
    {
        public override string ToString() => Version.DisplayName;
    }

    private static readonly BotCaptureDomain[] TrainingDomains = [BotCaptureDomain.Gameplay, BotCaptureDomain.Hacker];
    private Dictionary<BotCaptureDomain, BotTrainingState> botTrainingStates = [];
    private CancellationTokenSource? botTraining;
    private bool refreshingBotTraining;
    private bool changingBotCheckpoint;
    private bool closeAfterBotTraining;
    private string? botTrainingMessage;
    private string? lastOfflineBotExperiment;

    private string BotRoot => Path.Combine(options.SupportRoot, "bot-v1");
    private string BotDemoRoot => Path.Combine(BotRoot, "demonstrations");
    private BotCaptureDomain SelectedTrainingDomain => BotTrainingDomain.SelectedIndex == 1
        ? BotCaptureDomain.Hacker : BotCaptureDomain.Gameplay;
    private BotTrainingState? SelectedTrainingState => botTrainingStates.GetValueOrDefault(SelectedTrainingDomain);
    private bool BotSettingsAvailable => !closed && botTraining is null && !refreshingBotTraining
        && !changingBotCheckpoint && !transferringLibrary && !deletingBotClip;

    private async void ShowBotTraining(object? sender, RoutedEventArgs args)
    {
        Show(Workspace.Bot);
        await RefreshBotTrainingAsync();
    }

    private async void RefreshBotTraining(object? sender, RoutedEventArgs args) => await RefreshBotTrainingAsync();

    private async Task RefreshBotTrainingAsync()
    {
        if (closed || botTraining is not null || changingBotCheckpoint || refreshingBotTraining) return;
        refreshingBotTraining = true;
        UpdateBotTrainingUi();
        try
        {
            botTrainingStates = await Task.Run(() =>
            {
                var entries = BotCaptureSession.ReadLibraryManifests(BotDemoRoot)
                    .DistinctBy(entry => entry.Manifest.Id).ToDictionary(entry => entry.Manifest.Id);
                var library = BotCaptureSession.ResolveLibraryDomains(entries.Values.ToArray());
                return TrainingDomains.ToDictionary(domain => domain, domain =>
                {
                    var plan = BotTrainingJob.Plan(BotRoot, domain, library);
                    return new BotTrainingState(plan, new BotModelStore(BotRoot, domain).Catalog(),
                        library.Where(clip => clip.BotDomain == plan.Domain)
                            .Select(clip => new BotClipItem(entries[clip.Id].Folder, clip)).ToArray());
                });
            });
        }
        catch (Exception error)
        {
            botTrainingStates.Clear();
            botTrainingMessage = error.Message;
        }
        finally
        {
            refreshingBotTraining = false;
            if (!closed) PresentBotTrainingState();
        }
    }

    private void BotTrainingDomainChanged(object? sender, SelectionChangedEventArgs args)
    {
        botTrainingMessage = null;
        PresentBotTrainingState();
    }

    private void PresentBotTrainingState()
    {
        if (BotCheckpointPicker is null) return;
        var state = SelectedTrainingState;
        var selection = (BotCheckpointPicker.SelectedItem as BotCheckpointItem)?.Version.Id;
        var versions = state?.Checkpoints.Versions.Select(version => new BotCheckpointItem(version)).ToArray() ?? [];
        var chosen = versions.FirstOrDefault(item => item.Version.Id == selection)
            ?? versions.FirstOrDefault(item => item.Version.Id == state?.Checkpoints.ActiveId) ?? versions.FirstOrDefault();
        BotCheckpointPicker.ItemsSource = versions;
        BotCheckpointPicker.SelectedItem = chosen;
        BotActiveCheckpoint.Text = $"Active · {state?.Plan.PolicyName ?? "Built-in playing policy"}";
        var clipId = (BotDemos.SelectedItem as BotClipItem)?.Manifest.Id;
        BotDemos.ItemsSource = state?.Clips;
        BotDemos.SelectedItem = state?.Clips.FirstOrDefault(clip => clip.Manifest.Id == clipId);
        var count = state?.Clips.Count ?? 0;
        BotDemoSummary.Text = count == 1 ? "1 completed demonstration" : $"{count:N0} completed demonstrations";
        UpdateBotTrainingUi();
    }

    private void BotCheckpointChanged(object? sender, SelectionChangedEventArgs args) => UpdateBotTrainingUi();

    private void UpdateBotTrainingUi()
    {
        if (BotTrainingStatus is null || BotCheckpointScores is null) return;
        var state = SelectedTrainingState;
        var chosen = (BotCheckpointPicker.SelectedItem as BotCheckpointItem)?.Version;
        var available = BotSettingsAvailable;
        BotTrainingStatus.Text = botTrainingMessage ?? (refreshingBotTraining ? "Reading saved demonstrations…" : state?.Plan.Unavailable ?? "");
        BotTrainingDomain.IsEnabled = botTraining is null && !changingBotCheckpoint && !deletingBotClip;
        BotTrainButton.Content = botTraining is null ? "Train" : "Stop training";
        BotTrainButton.IsEnabled = botTraining is { } active ? !active.IsCancellationRequested
            : available && training is null && state?.Plan.CanTrain == true;
        BotTrainBothButton.IsEnabled = available && training is null && botTrainingStates.Values.Any(value => value.Plan.CanTrain);
        BotCheckpointPicker.IsEnabled = available && state?.Checkpoints.Versions.Count > 0;
        BotContinueFromDataset.IsEnabled = available && training is null && chosen is { Directory: not null }
            && chosen.Id.StartsWith("bot-", StringComparison.Ordinal);
        BotShowOfflineExperiment.IsVisible = lastOfflineBotExperiment is not null;
        BotUseCheckpoint.IsEnabled = available && chosen is not null && chosen.Id != state?.Checkpoints.ActiveId;
        BotRestoreCheckpoint.IsEnabled = available && state?.Checkpoints.PreviousId is not null;
        BotCheckpointScores.Text = chosen is null ? "" : string.Join(Environment.NewLine,
            chosen.Scores.Select(score => $"{score.Label}  {score.DisplayValue}"));
        UpdateBotClipUi();
    }

    private async void ActivateBotCheckpoint(object? sender, RoutedEventArgs args)
    {
        if (BotCheckpointPicker.SelectedItem is BotCheckpointItem selected)
            await ChangeBotCheckpointAsync(selected.Version.Id);
    }

    private async void RestoreBotCheckpoint(object? sender, RoutedEventArgs args) => await ChangeBotCheckpointAsync(null);

    private async Task ChangeBotCheckpointAsync(string? id)
    {
        if (!BotSettingsAvailable) return;
        var domain = SelectedTrainingDomain;
        var store = new BotModelStore(BotRoot, domain);
        changingBotCheckpoint = true;
        UpdateBotTrainingUi();
        try
        {
            var selected = await Task.Run(() => id is null ? store.RestorePrevious() : store.Activate(id));
            if (selected is not null) BotCheckpointReady(domain, selected.Policy.Name);
        }
        catch (Exception error) { botTrainingMessage = error.Message; }
        finally
        {
            changingBotCheckpoint = false;
            await RefreshBotTrainingAsync();
        }
    }

    private async void ToggleBotTraining(object? sender, RoutedEventArgs args)
    {
        if (botTraining is { } active)
        {
            active.Cancel();
            botTrainingMessage = "Stopping bot training…";
            UpdateBotTrainingUi();
            return;
        }
        await TrainBotsAsync([SelectedTrainingDomain]);
    }

    private async void TrainBothBots(object? sender, RoutedEventArgs args) => await TrainBotsAsync(TrainingDomains);

    private async void ContinueBotFromDataset(object? sender, RoutedEventArgs args)
    {
        if (!BotContinueFromDataset.IsEnabled
            || (BotCheckpointPicker.SelectedItem as BotCheckpointItem)?.Version.Directory is not { } checkpoint) return;
        var domain = SelectedTrainingDomain;
        var python = TrainingPython("bot");
        var script = Path.Combine(packageRoot, "training", "BotPython", "continue_bot_archive.py");
        if (!File.Exists(python) || !File.Exists(script))
        {
            botTrainingMessage = "The Linux bot trainer is missing. Run training/setup-training.sh bot.";
            UpdateBotTrainingUi();
            return;
        }

        var experiment = Path.Combine(BotRoot, "offline-experiments", $"run-{Guid.NewGuid():N}");
        var library = Path.Combine(experiment, "library");
        using var cancellation = new CancellationTokenSource();
        botTraining = cancellation;
        botTrainingMessage = $"{domain} · Preparing the archived expert dataset…";
        UpdateBotTrainingUi();
        try
        {
            Directory.CreateDirectory(experiment);
            var start = new ProcessStartInfo(python)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[] { "-B", "-u", script, "--support", options.SupportRoot,
                         "--checkpoint", checkpoint, "--output", library, "--vision", options.HostExecutable })
                start.ArgumentList.Add(argument);
            var result = await Task.Run(() => RunBotTrainerAsync(start, domain, cancellation.Token));
            await File.WriteAllTextAsync(Path.Combine(experiment, "training.log"), result.Output.Text);
            if (!File.Exists(Path.Combine(library, "comparison.json")))
            {
                cancellation.Token.ThrowIfCancellationRequested();
                throw new InvalidDataException(result.FailureMessage);
            }
            if (result.ExitCode != 0 && !result.Cancelled) throw new InvalidOperationException(result.FailureMessage);
            lastOfflineBotExperiment = library;
            botTrainingMessage = $"{domain} · Offline candidate and comparison saved to {library}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            botTrainingMessage = "Offline continuation stopped.";
        }
        catch (Exception error) { botTrainingMessage = error.Message; }
        finally
        {
            try
            {
                if (Directory.Exists(experiment))
                    foreach (var stage in Directory.EnumerateDirectories(experiment, ".continuation-*"))
                        Directory.Delete(stage, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            botTraining = null;
            if (closeAfterBotTraining) Close();
            else UpdateBotTrainingUi();
        }
    }

    private void ShowOfflineBotExperiment(object? sender, RoutedEventArgs args)
    {
        if (lastOfflineBotExperiment is not { } path) return;
        Try(() =>
        {
            using var process = Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { path } });
        });
    }

    private async Task TrainBotsAsync(IReadOnlyList<BotCaptureDomain> domains)
    {
        if (!BotSettingsAvailable || training is not null) return;
        using var cancellation = new CancellationTokenSource();
        botTraining = cancellation;
        botTrainingMessage = "Reading saved demonstrations…";
        UpdateBotTrainingUi();
        var outcomes = new List<string>();
        try
        {
            var library = await Task.Run(() => BotCaptureSession.Library(BotDemoRoot), cancellation.Token);
            foreach (var domain in domains)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                try
                {
                    outcomes.Add(await TrainBotAsync(domain, library, cancellation.Token));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception error) { outcomes.Add($"{domain} · {error.Message}"); }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { outcomes.Add("Bot training stopped."); }
        catch (Exception error) { outcomes.Add(error.Message); }
        finally
        {
            botTraining = null;
            botTrainingMessage = string.Join(Environment.NewLine, outcomes);
            if (closeAfterBotTraining) Close();
            else await RefreshBotTrainingAsync();
        }
    }

    private async Task<string> TrainBotAsync(BotCaptureDomain domain, IReadOnlyList<BotCaptureManifest> library,
        CancellationToken cancellationToken)
    {
        var plan = await Task.Run(() => BotTrainingJob.Plan(BotRoot, domain, library), cancellationToken);
        if (!plan.CanTrain) return $"{domain} · {plan.Unavailable}";
        cancellationToken.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        var script = Path.Combine(packageRoot, "training", "BotPython", "train_bot_job.py");
        var start = BotTrainingJob.PreparePython(BotRoot, TrainingPython("bot"), script, options.HostExecutable, id, plan);
        botTrainingMessage = $"{domain} · Training from {plan.Clips.Count:N0} saved clips…";
        UpdateBotTrainingUi();
        var result = await Task.Run(() => RunBotTrainerAsync(start, domain, cancellationToken));
        await File.WriteAllTextAsync(Path.Combine(BotTrainingJob.RunDirectory(BotRoot, id), "training.log"), result.Output.Text);
        if (result.Cancelled && !File.Exists(BotTrainingJob.CompletionPath(BotRoot, domain, id)))
            cancellationToken.ThrowIfCancellationRequested();
        if (result.ExitCode != 0 && !result.Cancelled) throw new InvalidOperationException(result.FailureMessage);
        var selected = await Task.Run(() => BotTrainingJob.VerifyCompleted(BotRoot, domain, id));
        return BotCheckpointReady(domain, selected.Policy.Name);
    }

    private string BotCheckpointReady(BotCaptureDomain domain, string name)
    {
        if (latestThinking?.Sight.Scope.Domain == domain) DisarmThinkingControl("Playback checkpoint changed.");
        if (botRun?.Domain == domain) StopBotPlayback("Bot stopped after the playback checkpoint changed.");
        return botTrainingMessage = $"{domain} · Using {name}.";
    }

    private async Task<TrainingProcessResult> RunBotTrainerAsync(ProcessStartInfo start, BotCaptureDomain domain, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start the bot trainer.");
        using var stop = token.Register(() => CaptureProcess.Terminate(process));
        var output = new TrainingOutputBuffer();
        var stdout = DrainAsync(process.StandardOutput.BaseStream, standardError: false);
        var stderr = DrainAsync(process.StandardError.BaseStream, standardError: true);
        await Task.WhenAll(process.WaitForExitAsync(), stdout, stderr).ConfigureAwait(false);
        return new(process.ExitCode, token.IsCancellationRequested, output.Current);

        async Task DrainAsync(Stream stream, bool standardError)
        {
            var bytes = new byte[4096];
            string? previous = null;
            int count;
            while ((count = await stream.ReadAsync(bytes).ConfigureAwait(false)) != 0)
            {
                var snapshot = output.Append(bytes.AsSpan(0, count), standardError);
                if (standardError || snapshot.LastMessage == previous) continue;
                previous = snapshot.LastMessage;
                var progress = snapshot.ProgressText ?? BotEpochProgress(previous);
                if (progress is null) continue;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!closed && botTraining is not null && !token.IsCancellationRequested)
                    {
                        botTrainingMessage = $"{domain} · {progress}";
                        UpdateBotTrainingUi();
                    }
                });
            }
            output.Complete(standardError);
        }
    }

    private static string? BotEpochProgress(string? line)
    {
        if (line?.StartsWith("{\"epoch\"", StringComparison.Ordinal) != true) return null;
        try
        {
            using var progress = JsonDocument.Parse(line);
            var epoch = progress.RootElement.GetProperty("epoch").GetInt32();
            var score = progress.RootElement.GetProperty("validation_exact_action_accuracy").GetDouble();
            return $"Epoch {epoch:N0} · held-out action agreement {score:P1}";
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return null; }
    }
}
