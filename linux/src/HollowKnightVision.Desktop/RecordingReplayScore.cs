using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed record RecordingReplayScore(string ScorePath, string Summary)
{
    internal static async Task<RecordingReplayScore> RunAsync(string reference, RecordingTrackingReplay replay,
        string replayRoot, string scorer, CancellationToken token)
    {
        if (!File.Exists(scorer)) throw new FileNotFoundException("Install the current Linux package to score replay reports.");

        var report = replay.Report;
        var traceName = Path.GetFileName(report.OutputPath?.Replace('\\', '/'));
        if (traceName is null || !traceName.StartsWith("path-", StringComparison.Ordinal)
            || !traceName.EndsWith(".json", StringComparison.Ordinal))
            throw new InvalidDataException("The report does not name a visual tracking trace.");
        var trace = Path.Combine(replay.DirectoryPath, traceName);
        var snapshot = Path.Combine(replay.DirectoryPath, "world-snapshot.json");
        if (!File.Exists(trace) || !File.Exists(snapshot))
            throw new FileNotFoundException("Keep the visual trace and world-snapshot.json beside the report before scoring.");
        if (File.GetAttributes(trace).HasFlag(FileAttributes.ReparsePoint)
            || File.GetAttributes(snapshot).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Choose a replay with local copies of its trace and world snapshot.");
        var visual = new RecordedInputPathStore(replay.DirectoryPath).Load(trace);
        if (visual.SourcePathId != report.SourcePathId || visual.GroundTruthSamples is { Count: > 0 })
            throw new InvalidDataException("The saved visual trace does not match the replay report.");
        using (var world = File.OpenRead(snapshot))
        {
            var digest = Convert.ToHexString(SHA256.HashData(world));
            if (!digest.Equals(report.WorldDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The world snapshot does not match the replay report.");
        }

        token.ThrowIfCancellationRequested();
        var scores = Path.Combine(replayRoot, "scores");
        var id = Guid.NewGuid().ToString("N");
        var staging = Directory.CreateDirectory(Path.Combine(scores, $".score-{id}")).FullName;
        try
        {
            // Reports record absolute paths from the originating machine. Give
            // the scorer a private copy referring to the files beside the report.
            var relocated = report with { OutputPath = trace, WorldSnapshotPath = snapshot };
            await File.WriteAllBytesAsync(Path.Combine(staging, "report.json"),
                JsonSerializer.SerializeToUtf8Bytes(relocated, new JsonSerializerOptions(JsonSerializerDefaults.Web)), token);
            await RunScorerAsync(reference, staging, scorer, token);

            var stagedScore = Path.Combine(staging, "score.json");
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(stagedScore, token));
            var result = document.RootElement;
            if (result.GetProperty("sourcePathID").GetGuid() != report.SourcePathId)
                throw new InvalidDataException("The score does not match the saved recording.");
            var coverage = result.GetProperty("coverage");
            var matched = coverage.GetProperty("matchedSamples").GetInt32();
            var total = coverage.GetProperty("totalTrackingSamples").GetInt32();
            var errors = result.GetProperty("camera").GetProperty("errorPixels");
            var summary = matched == 0 ? $"No exact receiver matches across {total:N0} tracking samples."
                : $"{matched:N0} of {total:N0} tracking samples matched receiver frames"
                    + $" · Camera p95 {errors.GetProperty("p95").GetDouble():G3} px"
                    + $" · Max {errors.GetProperty("max").GetDouble():G3} px";

            token.ThrowIfCancellationRequested();
            var destination = Path.Combine(scores, $"score-{id}.json");
            File.Move(stagedScore, destination);
            return new(destination, summary);
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task RunScorerAsync(string reference, string staging, string scorer, CancellationToken token)
    {
        var start = new ProcessStartInfo("python3")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-E", "-s", "-B", scorer, "--reference", reference, "--replay", staging })
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start) ?? throw new IOException("Could not start the replay scorer.");
            using var cancel = token.Register(() => CaptureProcess.Terminate(process));
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(process.WaitForExitAsync(), output, errors);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidDataException((await errors).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault() ?? $"Replay scoring exited with code {process.ExitCode}.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            throw new FileNotFoundException("Install Python 3 to score saved replays.", error);
        }
    }
}
