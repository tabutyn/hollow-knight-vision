using System.Globalization;
using System.Text.Json;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal static class VisionLibraryArchive
{
    private static readonly HashSet<string> StencilContexts = StencilInitializationPolicy.AllContexts
        .Select(context => context.Identifier).Where(identifier => identifier != "game")
        .ToHashSet(StringComparer.Ordinal);

    private static readonly string[] LibraryEntries =
    [
        "labeling-v1", "models-v1", "bot-v1", "input-paths-v1", "gameplay-atlas-v1", "hacker-atlas-v1",
        RecordingTrackingReplay.LibraryDirectoryName, LiveReplayEvaluation.LibraryDirectoryName, "tracking-steps",
        "atlas-states-v1", "live-world-v3", "Notebooks", "gym-calibrations", "training-transfer-v1",
        "menu-stencil-live-v1", "object-catalog-v1.json", "initialization-language-v1.txt", "player-ops-v1.json",
        "atlas-waypoints-v1.json", "read-game-text-v1.txt", "game-text-language-v1.txt", "game-text-review-v1.json",
        GroundTruthLineStore.Filename, AtlasPathLinkStore.Filename, HudStencilTemplate.Filename
    ];

    internal static bool IsStencilExample(SavedLabelingExample example) =>
        StencilContexts.Contains(StencilInitializationPolicy.NormalizeContext(example.Manifest.ContextIdentifier));

    internal static string BackupRoot(string supportRoot) =>
        Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(supportRoot)))
            ?? throw new InvalidOperationException("Choose a Vision library directory."), "HollowKnightVision Backups");

    internal static string? ResetStencils(string supportRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(supportRoot));
        var examples = Path.Combine(root, "labeling-v1", "examples");
        ValidateUnlinkedPath(root, examples);
        var paths = new LabelingExampleStore(examples).Inspect().Where(IsStencilExample)
            .Select(example => example.DirectoryPath).Concat([
                Path.Combine(root, "menu-stencil-live-v1"),
                MenuStencilCalibration.WritablePath(examples),
                Path.Combine(root, HudStencilTemplate.Filename)
            ]);
        return Archive(root, "stencils", paths);
    }

    internal static string? FactoryReset(string supportRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(supportRoot));
        var training = Path.Combine(root, "training-v1");
        ValidateUnlinkedPath(root, training);
        var trainingData = Directory.Exists(training)
            ? Directory.EnumerateFileSystemEntries(training).Where(path => Path.GetFileName(path) != "runtime")
            : Enumerable.Empty<string>();
        return Archive(root, "factory", LibraryEntries.Select(name => Path.Combine(root, name)).Concat(trainingData));
    }

    private static string? Archive(string root, string kind, IEnumerable<string> sources)
    {
        var paths = sources.Where(path => File.Exists(path) || Directory.Exists(path)).ToArray();
        if (paths.Length == 0) return null;
        foreach (var path in paths) ValidateUnlinkedPath(root, path);

        var backupRoot = BackupRoot(root);
        ValidateUnlinkedPath(Path.GetDirectoryName(root)!, backupRoot);
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var backup = Path.Combine(backupRoot, $"{kind}-{timestamp}-{Guid.NewGuid():N}");
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(backup);
        var moved = new Stack<(string Source, string Target, bool Directory)>();
        try
        {
            var manifest = Path.Combine(backup, "backup.json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                sourceLibrary = root,
                reset = kind,
                items = paths.Select(path => Path.GetRelativePath(root, path)).ToArray()
            }));
            foreach (var source in paths)
            {
                var target = Path.Combine(backup, Path.GetRelativePath(root, source));
                var directory = Directory.Exists(source);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Move(source, target, directory);
                moved.Push((source, target, directory));
            }
            return backup;
        }
        catch (Exception error)
        {
            var failures = new List<Exception> { error };
            while (moved.TryPop(out var item))
            {
                try { Move(item.Target, item.Source, item.Directory); }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    failures.Add(rollback);
                }
            }
            if (failures.Count > 1)
                throw new IOException($"The reset was interrupted. Recover the remaining files from {backup}.",
                    new AggregateException(failures));
            throw;
        }
    }

    private static void Move(string source, string target, bool directory)
    {
        if (directory) Directory.Move(source, target);
        else File.Move(source, target);
    }

    private static void ValidateUnlinkedPath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." || Path.IsPathRooted(relative) || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            throw new InvalidOperationException("The reset path is outside the Vision library.");
        var current = root;
        if (!Path.Exists(current)) return;
        foreach (var component in relative.Split(Path.DirectorySeparatorChar))
        {
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"Reset cannot move data through the linked path {current}.");
            current = Path.Combine(current, component);
            if (!Path.Exists(current)) return;
        }
        if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"Reset cannot move the linked path {current}.");
    }
}
