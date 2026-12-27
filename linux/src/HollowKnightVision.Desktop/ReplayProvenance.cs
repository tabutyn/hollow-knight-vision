using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal static class ReplayProvenance
{
    internal static IReadOnlyDictionary<string, string> ReadBuildInfo(string packageRoot)
    {
        try
        {
            var path = Path.Combine(packageRoot, "runtime-build-info.json");
            if (File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(path)) is { } info)
                return info;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new Dictionary<string, string>();
    }

    internal static string? Fingerprint(DesktopOptions options, string? game,
        IReadOnlyList<LabelingActiveModelArtifact> selection, CancellationToken token)
    {
        if (game is null) return null;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Add("hkv-linux-replay-inputs-v1");
            Add(Environment.OSVersion.VersionString);
            Add(Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Add(options.GroundAudits?.RecordsPngFrames == true ? "png-audit" : "no-png-audit");
            Add(options.GroundAudits?.RecordsRawFrames == true ? "raw-audit" : "no-raw-audit");
            FileHash("capture-host", options.HostExecutable);

            FileHash("game-executable", game);
            var managed = Path.Combine(Path.GetDirectoryName(game)!, "hollow_knight_Data", "Managed");
            FileHash("game-assembly", Path.Combine(managed, "Assembly-CSharp.dll"));
            FileHash("modding-api", Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll"));
            var mods = Path.Combine(managed, "Mods");
            foreach (var file in Directory.EnumerateFiles(mods, "*.dll", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                FileHash(Path.GetRelativePath(managed, file), file);

            foreach (var file in AutoNavigationRunner.GymStencilInputs(options.SupportRoot).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal))
                FileHash(Path.GetRelativePath(options.SupportRoot, file), file);

            if (selection.Count == 0)
                AddDetector(Path.Combine(options.PackageRoot, "models", "shared-object-model"), null);
            else
                foreach (var artifact in selection)
                    AddDetector(Path.GetDirectoryName(artifact.ModelPath)!, artifact);

            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

            void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\0"));

            void FileHash(string identity, string path)
            {
                token.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(path);
                Add(identity);
                hash.AppendData(SHA256.HashData(stream));
            }

            void AddDetector(string directory, LabelingActiveModelArtifact? artifact)
            {
                if (artifact?.TrainedClassIdentifiers is { Count: 0 }) return;
                var manifestPath = Path.Combine(directory, "training.json");
                FileHash("detector-manifest", manifestPath);
                using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
                var root = manifest.RootElement;
                var filename = root.GetProperty("modelFilename").GetString();
                if (string.IsNullOrEmpty(filename) || filename != Path.GetFileName(filename))
                    throw new InvalidDataException("Invalid replay detector filename.");
                FileHash("detector-model", Path.Combine(directory, filename));
                var (_, enabled) = OnnxObjectDetector.ReadClasses(directory, root, artifact?.TrainedClassIdentifiers);
                foreach (var identifier in enabled.Order(StringComparer.Ordinal)) Add(identifier);
                foreach (var calibration in OnnxObjectDetector.ActorCalibrationFingerprints(
                    directory, root, enabled, artifact?.SourceRunIdentifier))
                    Add(calibration);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
