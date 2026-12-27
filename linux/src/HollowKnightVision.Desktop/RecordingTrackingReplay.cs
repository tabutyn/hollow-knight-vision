using System.Text.Json;
using System.Text.Json.Serialization;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal sealed record RecordingTrackingFrame(int Index, double CaptureTimestamp, ulong CaptureGeneration, string Source,
    string TrackerState, bool AdmitsTracking, bool GroundVerified, bool RequiresWorldRecovery,
    VisualSceneDiscontinuityTracker.Cut? SceneCut, int InlierCount,
    AtlasPoint PublishedCamera, string? WorldState, string? WorldDiagnostic, double? MaskAgeSeconds);

internal sealed record RecordingTrackingReplay(VisualProductionReplayReport Report, string DirectoryPath,
    IReadOnlyDictionary<int, RecordingTrackingFrame> Frames)
{
    internal const string LibraryDirectoryName = "tracking-replays-v1";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    internal static RecordingTrackingReplay Load(string reportPath, VisualReplayArchiveReader archive, CancellationToken token)
    {
        var manifest = archive.Manifest;
        var directory = Path.GetDirectoryName(Path.GetFullPath(reportPath))!;
        using var stream = File.OpenRead(reportPath);
        var report = JsonSerializer.Deserialize<VisualProductionReplayReport>(stream, Json)
            ?? throw new InvalidDataException("The tracking replay has an empty report.");
        if (report.SchemaVersion != 3 || report.SourcePathId != manifest.PathId || report.ArchiveFrameCount != manifest.Frames.Count
            || report.Frames <= 0 || report.Frames > manifest.Frames.Count || report.MissingFrameIndices is null
            || report.SourceArchiveFingerprint is { } fingerprint
                && !string.Equals(fingerprint, VisualProductionReplay.ArchiveFingerprint(archive), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The tracking report does not match this recording.");

        // A copied report can still be reviewed on another machine. Its absolute paths are informational.
        var frames = new Dictionary<int, RecordingTrackingFrame>();
        foreach (var line in File.ReadLines(Path.Combine(directory, "frames.jsonl")))
        {
            token.ThrowIfCancellationRequested();
            var sample = JsonSerializer.Deserialize<RecordingTrackingFrame>(line, Json)
                ?? throw new InvalidDataException("A replay frame is empty.");
            if ((uint)sample.Index >= (uint)manifest.Frames.Count || manifest.Frames[sample.Index] is not { FileName: not null } source
                || source.CaptureGeneration != sample.CaptureGeneration || source.CaptureTimestamp != sample.CaptureTimestamp
                || !frames.TryAdd(sample.Index, sample))
                throw new InvalidDataException("A tracking result does not match its archived frame.");
        }
        if (frames.Count != report.Frames) throw new InvalidDataException("The tracking replay has missing frame results.");
        return new(report, directory, frames);
    }
}
