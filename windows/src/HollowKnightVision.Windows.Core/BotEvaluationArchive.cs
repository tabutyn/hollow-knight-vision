using System.Text.Json;

namespace HollowKnightVision.Windows.Core;

public sealed record BotRecordedDecision(long Generation, double CaptureTimestamp, InputButtons Action,
    InputButtons Previous, bool Queued);

/// <summary>Opens published bot evaluations without treating them as training demonstrations.</summary>
public sealed record BotEvaluationArchive(string Folder, BotCaptureManifest Manifest, string Model,
    string? ActionSource, RecordedVisualFrameArchive? VisualFrames)
{
    internal const string DecisionFile = "decision-trace.jsonl";
    private const string MetadataFile = "evaluation.json";

    private sealed record Metadata(string Kind, string Domain, string ModelName, string? ActionSource,
        bool? ExpertDemonstration, RecordedVisualFrameArchive? VisualFrameArchive);

    public static BotEvaluationArchive Open(string folder)
    {
        folder = Path.GetFullPath(folder);
        if (!File.Exists(Path.Combine(folder, MetadataFile)) && File.Exists(Path.Combine(folder, "clip", MetadataFile)))
            folder = Path.Combine(folder, "clip");
        var metadata = JsonSerializer.Deserialize<Metadata>(File.ReadAllBytes(Path.Combine(folder, MetadataFile)), BotCaptureSession.Json);
        var manifest = JsonSerializer.Deserialize<BotCaptureManifest>(File.ReadAllBytes(Path.Combine(folder, "manifest.json")),
            BotCaptureSession.Json);
        if (metadata is not { Kind: "bot-evaluation", Domain: "gameplay" or "hacker", ExpertDemonstration: false }
            || manifest is not { Status: "completed" or "interrupted",
                SchemaVersion: 1 or BotRecordingContract.SchemaVersion }
            || manifest.ExpertDemonstration == true || manifest.Id == Guid.Empty || manifest.BotDomain != metadata.Domain
            || !double.IsFinite(manifest.StartedAt) || !double.IsFinite(manifest.Duration) || manifest.Duration < 0)
            throw new InvalidDataException("The selected archive is not a published bot evaluation.");
        return new(folder, manifest, metadata.ModelName ?? manifest.DetectorVersion, metadata.ActionSource, metadata.VisualFrameArchive);
    }

    public static IReadOnlyList<BotEvaluationArchive> Library(string root)
    {
        if (!Directory.Exists(root)) return [];
        var results = new List<BotEvaluationArchive>();
        foreach (var domain in new[] { "gameplay", "hacker" })
        {
            var directory = Path.Combine(root, domain);
            if (!Directory.Exists(directory)) continue;
            foreach (var folder in Directory.EnumerateDirectories(directory, "demo-*"))
            {
                try { results.Add(Open(folder)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
            }
        }
        return results.OrderByDescending(item => item.Manifest.CreatedAt).ToArray();
    }

    internal Dictionary<(ulong Generation, double CapturedAt), BotRecordedDecision> ReadDecisions(CancellationToken token)
    {
        var result = new Dictionary<(ulong, double), BotRecordedDecision>();
        var path = Path.Combine(Folder, DecisionFile);
        if (!File.Exists(path)) return result;
        foreach (var line in File.ReadLines(path))
        {
            token.ThrowIfCancellationRequested();
            if (JsonSerializer.Deserialize<BotRecordedDecision>(line, BotCaptureSession.Json) is { Generation: >= 0 } decision
                && double.IsFinite(decision.CaptureTimestamp))
                result.TryAdd(((ulong)decision.Generation, decision.CaptureTimestamp), decision);
        }
        return result;
    }
}
