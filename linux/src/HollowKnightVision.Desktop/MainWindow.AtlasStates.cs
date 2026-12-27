using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private AtlasStatesWindow? atlasStatesWindow;
    private AtlasStateStore GameplayStates => new(Path.Combine(GameplayRoot, "states"));

    private async void ShowAtlasStates(object? sender, RoutedEventArgs args)
    {
        if (atlasStatesWindow is not null || playerOpsBusy || profileAtlasChanging) return;
        var hacker = workspace == Workspace.Atlas;
        if (!hacker && workspace != Workspace.GameplayAtlas) return;
        if (hacker ? atlasOperation is not null
            : gameplayOperation is not null || gameplayRecorder is not null || finishingGameplayRecording) return;

        AtlasStatesWindow window = null!;
        window = new(hacker ? "Hacker" : "Gameplay",
            (action, entry, name) => RunAtlasStateActionAsync(window, hacker, action, entry, name));
        atlasStatesWindow = window;
        window.Opened += async (_, _) =>
        {
            try
            {
                window.SetEntries(await ReadAtlasStateEntriesAsync(hacker));
                window.SetBusy(false, "");
            }
            catch (Exception error) { window.SetBusy(false, error.Message); }
        };
        try { await window.ShowDialog(this); }
        finally { atlasStatesWindow = null; }
    }

    private Task<AtlasStatesWindow.Entry[]> ReadAtlasStateEntriesAsync(bool hacker)
    {
        var activeWorld = hacker ? null : gameplayMap?.WorldDirectory;
        var profile = hacker ? atlasProfile : null;
        var hackerHasRooms = atlasSnapshot is { RoomCount: > 0 };
        return Task.Run(() =>
        {
            if (!hacker)
                activeWorld ??= SelectedGameplayWorld();
            var states = GameplayStates;
            var named = hacker ? atlasStore.ListStates() : states.List();
            var worldAvailable = activeWorld is not null && GameplayWorldHasEvidence(activeWorld);
            if (activeWorld is not null) profile = SaveProfileAtlas.Read(activeWorld);
            var activeName = profile is null ? "Auto Save" : $"{profile.Name} · Auto Save";
            var roomBytes = hacker ? atlasStore.ActiveBytes(ActiveHackerArchiveKey(profile)) : 0;
            if (hacker && roomBytes == 0) roomBytes = atlasStore.ActiveBytes(profile: null);
            var active = new AtlasStatesWindow.Entry(null, activeName,
                hacker ? roomBytes : worldAvailable ? FileCount(activeWorld!) : 0, hacker ? hackerHasRooms : worldAvailable);
            return new[] { active }.Concat(named.Select(state =>
            {
                long? size;
                try { size = hacker ? atlasStore.NamedBytes(state) : FileCount(states.WorldPath(state)); }
                catch (Exception error) when (error is AtlasStateStoreException or IOException or UnauthorizedAccessException) { size = null; }
                return new AtlasStatesWindow.Entry(state, state.Name, size, true);
            })).ToArray();
        });

        static long? FileCount(string directory)
        {
            try { return AtlasStateStore.FileByteCount(directory); }
            catch (Exception error) when (error is AtlasStateStoreException or IOException or UnauthorizedAccessException) { return null; }
        }
    }

    private async Task RunAtlasStateActionAsync(AtlasStatesWindow window, bool hacker,
        AtlasStateAction action, AtlasStatesWindow.Entry? entry, string name)
    {
        if (window.IsBusy || playerOpsBusy || (hacker ? atlasOperation is not null : gameplayOperation is not null)
            || !hacker && (gameplayRecorder is not null || finishingGameplayRecording)) return;
        if (action == AtlasStateAction.Load && entry?.State is null || action == AtlasStateAction.Delete && entry is null) return;
        var message = action switch
        {
            AtlasStateAction.Save => "Saving Atlas state…",
            AtlasStateAction.New => "Starting a new Atlas…",
            AtlasStateAction.Load => "Loading Atlas state…",
            _ => "Deleting Atlas…"
        };
        window.SetBusy(true, message);
        try
        {
            if (action == AtlasStateAction.Delete && !await window.ConfirmDeleteAsync(entry!))
            {
                window.SetBusy(false, "Delete cancelled.");
                return;
            }
            var finished = false;
            if (hacker) await RunAtlasOperationAsync(message, RunAsync);
            else await RunGameplayOperationAsync(message, RunAsync);
            if (action == AtlasStateAction.Save && finished) window.ResetName();
            window.SetEntries(await ReadAtlasStateEntriesAsync(hacker));
            window.SetBusy(false, Status.Text ?? "");

            async Task RunAsync(CancellationToken token)
            {
                if (hacker) await ChangeHackerAtlasStateAsync(action, entry?.State, name, token);
                else await ChangeGameplayAtlasStateAsync(action, entry?.State, name, token);
                finished = true;
            }
        }
        catch (Exception error) { window.SetBusy(false, error.Message); }
    }

    private async Task ChangeHackerAtlasStateAsync(AtlasStateAction action, AtlasSavedState? state,
        string name, CancellationToken token)
    {
        if (action == AtlasStateAction.Delete && state is { } named)
        {
            await Task.Run(() => atlasStore.DeleteState(named), token);
            SetStatus($"Deleted {named.Name}.");
            return;
        }
        var current = atlasCapture;
        var owner = atlasProfile;
        var offsets = new Dictionary<string, AtlasPoint>(atlasOffsets);
        if (action == AtlasStateAction.Save)
        {
            var saved = await Task.Run(() =>
            {
                var archive = current.Archive(offsets);
                if (archive.Rooms.Count == 0) throw new InvalidOperationException("Map a room before saving a Hacker Atlas state.");
                return atlasStore.SaveState(name, owner, archive);
            }, token);
            SetStatus($"Saved {saved.Name}.");
            return;
        }

        var (active, next, backup) = await Task.Run(() =>
        {
            var archive = state is not null ? atlasStore.LoadState(state) : null;
            var replacement = new HackerAtlasCapture(archive, AutoNavigationRunner.ReadHudStencil(options.SupportRoot));
            var next = archive ?? replacement.Archive(new Dictionary<string, AtlasPoint>());
            var previous = action == AtlasStateAction.Delete ? null
                : atlasInitialized ? current.Archive(offsets) : ReadCurrentHackerAtlas().Archive;
            var backup = previous is { Rooms.Count: > 0 }
                ? atlasStore.SaveState(PreviousAtlasName(action), owner, previous) : null;
            token.ThrowIfCancellationRequested();
            WriteCurrentHackerAtlas(next, owner);
            return (replacement, next, backup);
        }, token);
        ReplaceAtlas(active, owner, next.RoomOffsets, active.Snapshot(), needsSave: false);
        savedAtlasRevision = atlasRevision;
        SetStatus(AtlasReplacementStatus(action, state, backup));
    }

    private async Task ChangeGameplayAtlasStateAsync(AtlasStateAction action, AtlasSavedState? state,
        string name, CancellationToken token)
    {
        var states = GameplayStates;
        if (action == AtlasStateAction.Delete && state is { } named)
        {
            await Task.Run(() => states.Delete(named), token);
            SetStatus($"Deleted {named.Name}.");
            return;
        }
        var current = gameplayMap?.WorldDirectory ?? SelectedGameplayWorld();
        if (action == AtlasStateAction.Save)
        {
            var saved = await Task.Run(() =>
            {
                if (!GameplayWorldHasEvidence(current))
                    throw new InvalidOperationException("Map a room before saving a Gameplay Atlas state.");
                return states.Save(name, destination => GameplayAtlasCapture.CopyWorld(current, destination, token));
            }, token);
            SetStatus($"Saved {saved.Name}.");
            return;
        }

        if (action == AtlasStateAction.Delete && (Path.GetDirectoryName(current) != GameplayRoot
            || new DirectoryInfo(current).LinkTarget is not null))
            throw new InvalidOperationException("The active Gameplay world is outside the managed Atlas directory.");
        var next = NewGameplayWorld(action == AtlasStateAction.Load ? "restored" : "reset");
        var (active, backup) = await Task.Run(() =>
        {
            try
            {
                var retainPrevious = action != AtlasStateAction.Delete && GameplayWorldHasEvidence(current);
                if (state is not null)
                {
                    var world = states.WorldPath(state);
                    if (state.Profile != SaveProfileAtlas.Read(world))
                        throw new InvalidDataException("The saved Gameplay Atlas profile is inconsistent.");
                    GameplayAtlasCapture.CopyWorld(GameplayWorldSource(world), next, token);
                }
                else Directory.CreateDirectory(next);
                if (Directory.Exists(current)) SaveProfileAtlas.PreserveOwner(current, next);
                else if (state?.Profile is { } profile) profile.Write(next);
                var replacement = CreateGameplayMap(next);
                var backup = retainPrevious
                    ? states.Save(PreviousAtlasName(action), destination => GameplayAtlasCapture.CopyWorld(current, destination, token))
                    : null;
                token.ThrowIfCancellationRequested();
                RememberGameplayWorld(next);
                return (replacement, backup);
            }
            catch
            {
                try { if (Directory.Exists(next)) Directory.Delete(next, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }, token);
        gameplayMapping = false;
        gameplayGeneration++;
        InstallGameplayMap(active);
        if (action == AtlasStateAction.Delete && Directory.Exists(current))
            await Task.Run(() => Directory.Delete(current, recursive: true));
        SetStatus(AtlasReplacementStatus(action, state, backup));
    }

    private static bool GameplayWorldHasEvidence(string world)
    {
        if (!File.Exists(Path.Combine(world, "manifest.json"))) return false;
        using var session = SceneSessionStore.OpenReadOnly(world);
        return session.Manifest.Observations.Count > 0;
    }

    private static string GameplayWorldSource(string root) =>
        new[] { root, Path.Combine(root, "live-world"), Path.Combine(root, "world"), Path.Combine(root, "world", "live-world") }
            .FirstOrDefault(path => File.Exists(Path.Combine(path, "manifest.json")))
        ?? throw new InvalidDataException("The selected folder contains no Gameplay world manifest.");

    private static string PreviousAtlasName(AtlasStateAction action) => action == AtlasStateAction.Load
        ? "Before load" : "Before new Atlas";

    private static string AtlasReplacementStatus(AtlasStateAction action, AtlasSavedState? state, AtlasSavedState? backup)
    {
        var status = action switch
        {
            AtlasStateAction.Load => $"Loaded {state!.Name}.",
            AtlasStateAction.Delete => "Deleted the previous Auto Save and opened an empty Atlas.",
            _ => "Started a new Atlas."
        };
        return backup is null ? status : $"{status} Previous Auto Save is available as {backup.Name}.";
    }
}
