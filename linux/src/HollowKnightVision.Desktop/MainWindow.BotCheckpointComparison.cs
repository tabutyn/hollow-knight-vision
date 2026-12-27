using System.Diagnostics;
using System.Text.Json;
using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private bool comparingBotCheckpoints;

    private async void OpenBotCheckpointComparison(object? sender, RoutedEventArgs args)
    {
        if (comparingBotCheckpoints || !BotSettingsAvailable) return;
        comparingBotCheckpoints = true;
        try
        {
            var domain = SelectedTrainingDomain;
            var selected = (BotCheckpointPicker.SelectedItem as BotCheckpointItem)?.Version.Id;
            var catalog = SelectedTrainingState?.Checkpoints ?? new BotCheckpointCatalog([], null, null);
            var versions = await Task.Run(() => catalog.Versions.Select(BotCheckpointComparisonChoice.Read)
                .OfType<BotCheckpointComparisonChoice>().ToArray());
            if (closed) return;
            if (versions.Length == 0)
            {
                SetStatus($"Import or train a verified {domain} checkpoint with held-out demonstrations.");
                return;
            }
            await new BotCheckpointComparisonWindow(domain, versions, selected, catalog.ActiveId, RunBotComparisonAsync).ShowDialog(this);
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally { comparingBotCheckpoints = false; }
    }

    private async Task<BotCheckpointComparisonResult> RunBotComparisonAsync(IReadOnlyList<BotCheckpointComparisonChoice> checkpoints,
        string? dataset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var python = TrainingPython("bot");
        var script = Path.Combine(packageRoot, "training", "BotPython", "evaluate_bot_checkpoints.py");
        if (!File.Exists(python) || !File.Exists(script))
            throw new FileNotFoundException("The Linux bot evaluator is missing. Run training/setup-training.sh bot from the installed package.");

        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(dataset is null ? "--support" : "--dataset");
        start.ArgumentList.Add(dataset ?? options.SupportRoot);
        foreach (var checkpoint in checkpoints) start.ArgumentList.Add(checkpoint.Directory);

        using var process = Process.Start(start) ?? throw new IOException("Could not start the bot evaluator.");
        using var stop = token.Register(() => CaptureProcess.Terminate(process));
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), output, errors).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException((await errors).Trim() is { Length: > 0 } error
                ? error : $"The bot evaluator exited with code {process.ExitCode}.");
        return BotCheckpointComparisonResult.Parse(await output, checkpoints);
    }
}

internal sealed record BotCheckpointComparisonChoice(BotCheckpointVersion Version, string Directory,
    int ObservationSchema, string DatasetHash)
{
    public override string ToString()
    {
        var suffix = Version.Id.Length > 8 ? Version.Id[^8..] : Version.Id;
        return $"{suffix} · {Version.Name}";
    }

    internal static BotCheckpointComparisonChoice? Read(BotCheckpointVersion version)
    {
        if (version.Directory is not { } directory) return null;
        try
        {
            using var stream = File.OpenRead(Path.Combine(directory, "manifest.json"));
            if (stream.Length > 2 * 1024 * 1024) return null;
            using var manifest = JsonDocument.Parse(stream);
            var data = manifest.RootElement;
            if (data.GetProperty("schemaVersion").TryGetInt32(out var schema)
                && data.GetProperty("datasetSHA256").GetString() is { Length: 64 } hash
                && hash.All(Uri.IsHexDigit) && data.GetProperty("validationSessions").GetArrayLength() > 0)
                return new(version, directory, schema, hash);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException) { return null; }
    }
}

internal sealed record BotCheckpointHeadScore(string Name, double BalancedAccuracy, int[] Support);
internal sealed record BotCheckpointHistoryScore(double NegativeLogLikelihood, double ExactActionAccuracy, BotCheckpointHeadScore[] Heads);
internal sealed record BotCheckpointMeasuredScore(string Checkpoint, BotCheckpointHistoryScore RecordedActionHistory,
    BotCheckpointHistoryScore OwnActionHistory);
internal sealed record BotCheckpointComparisonReport(int SchemaVersion, int ObservationSchemaVersion, string Evaluation, string DatasetSHA256,
    string[] ValidationSessions, int ValidationExamples, BotCheckpointMeasuredScore[] Checkpoints);

internal sealed record BotCheckpointComparisonResult(BotCheckpointComparisonReport Report, string Json)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static BotCheckpointComparisonResult Parse(string json, IReadOnlyList<BotCheckpointComparisonChoice> checkpoints)
    {
        var report = JsonSerializer.Deserialize<BotCheckpointComparisonReport>(json, JsonOptions)
            ?? throw new InvalidDataException("The bot evaluator returned an empty report.");
        if (report.SchemaVersion != 1 || report.Evaluation != "recorded-expert-states"
            || report.ObservationSchemaVersion != checkpoints[0].ObservationSchema || report.DatasetSHA256 != checkpoints[0].DatasetHash
            || report.ValidationSessions is not { Length: > 0 }
            || report.ValidationExamples <= 0 || report.Checkpoints is null
            || !report.Checkpoints.Select(item => item.Checkpoint).SequenceEqual(checkpoints.Select(checkpoint => checkpoint.Version.Id)))
            throw new InvalidDataException("The bot evaluation report does not match the selected checkpoints.");
        return new(report, json);
    }
}
