using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private static readonly FilePickerFileType AtlasArchiveType = new("Hacker Atlas") { Patterns = ["*.zip"] };
    private HackerAtlasArchiveStore atlasStore = null!;
    private HackerAtlasCapture atlasCapture = new();
    private HackerAtlasOutput? atlasSnapshot;
    private HackerRoomLayout atlasLayout = HackerRoomLayout.Empty;
    private readonly Dictionary<string, AtlasPoint> atlasOffsets = new(StringComparer.Ordinal);
    private SaveProfileAtlas? atlasProfile;
    private bool atlasInitialized;
    private bool atlasLive;
    private ulong atlasRevision;
    private ulong savedAtlasRevision;
    private bool atlasCloseQueued;
    private CancellationTokenSource? atlasOperation;
    private Task<HackerAtlasOutput?>? atlasFrameJob;
    private Task? atlasAutosave;
    private double nextAtlasAutosave;
    private double atlasLastCapture = double.NegativeInfinity;

    private void InitializeAtlas()
    {
        atlasStore = new(Path.Combine(options.SupportRoot, "hacker-atlas-v1"));
        InitializeAtlasEditing();
        RefreshAtlasRooms();
    }

    private void ShowAtlas(object? sender, RoutedEventArgs args)
    {
        if (prefersGameplayAtlas) ShowGameplayAtlas(sender, args);
        else ShowHackerAtlas(sender, args);
    }

    private async void ShowHackerAtlas(object? sender, RoutedEventArgs args)
    {
        prefersGameplayAtlas = false;
        Show(Workspace.Atlas);
        ReloadAtlasWaypoints();
        if (atlasTool == AtlasTool.Waypoints) PresentAtlasOverlay();
        if (atlasInitialized || atlasOperation is not null) return;
        await RunAtlasOperationAsync("Opening the current Atlas…", async token =>
        {
            var loaded = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return ReadCurrentHackerAtlas();
            });
            if (loaded.Archive is { } archive)
                await InstallAtlasAsync(archive, loaded.Profile);
            else
            {
                atlasProfile = loaded.Profile;
                atlasInitialized = true;
                SetStatus("Map a live game or open an Atlas recording.");
            }
        });
    }

    private async void ToggleAtlasLive(object? sender, RoutedEventArgs args)
    {
        if (atlasOperation is not null) { atlasOperation.Cancel(); return; }
        if (atlasLive)
        {
            atlasLive = false;
            await RunAtlasOperationAsync("Saving the current Atlas…", async _ =>
            {
                await SaveCurrentAtlasAsync();
                SetStatus("Live mapping stopped.");
            });
            return;
        }
        if (capture.Frame is null || StockGameSelected)
        {
            SetStatus("Start the modded game and wait for the game preview.");
            return;
        }
        if (controlsChanging || recordingChanging) return;
        await RunAtlasOperationAsync("Starting live Atlas mapping…", async token =>
        {
            var active = atlasCapture;
            await Task.Run(() => active.ConfigureHud(AutoNavigationRunner.ReadHudStencil(options.SupportRoot)), token);
            token.ThrowIfCancellationRequested();
            StartGameReceiver();
            atlasLive = true;
            SetStatus("Live mapping is on. Use Controls or play in the game window to explore.");
        });
    }

    private async void OpenAtlas(object? sender, RoutedEventArgs args)
    {
        if (atlasOperation is not null) return;
        await RunAtlasOperationAsync("Opening Atlas evidence…", async token =>
        {
            using var item = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open an Atlas or recorded input path",
                FileTypeFilter = [new FilePickerFileType("Atlas or recorded input path") { Patterns = ["*.zip", "*.json"] }]
            })).SingleOrDefault();
            if (item is null) { SetStatus("Atlas open cancelled."); return; }
            var path = item.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local file.");
            await SaveCurrentAtlasAsync();
            if (string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.GetFileName(path), "hacker.json", StringComparison.OrdinalIgnoreCase))
            {
                SetStatus("Building the Atlas from frame-matched camera telemetry…");
                var rebuilt = await Task.Run(() => HackerAtlasCapture.Rebuild(path,
                    AutoNavigationRunner.ReadHudStencil(options.SupportRoot), token), token);
                ReplaceAtlas(rebuilt, atlasProfile, null, rebuilt.Snapshot(), needsSave: true);
                SetStatus($"Rebuilt the Atlas from {Path.GetFileName(path)}.");
            }
            else
            {
                var loaded = await Task.Run(() => HackerAtlasArchiveStore.OpenFile(path, token), token);
                await InstallAtlasAsync(loaded.Archive, atlasProfile ?? loaded.Profile);
                atlasRevision++;
                SetStatus($"Opened {Path.GetFileName(path)}.");
            }
        });
    }

    private async void SaveAtlas(object? sender, RoutedEventArgs args) => await SaveAtlasAsync(forMac: false);
    private async void SaveMacAtlas(object? sender, RoutedEventArgs args) => await SaveAtlasAsync(forMac: true);

    private async Task SaveAtlasAsync(bool forMac)
    {
        if (atlasOperation is not null || atlasSnapshot is not { RoomCount: > 0 }) return;
        await RunAtlasOperationAsync("Saving a copy of the Atlas…", async token =>
        {
            using var item = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = forMac ? "Save a Hacker Atlas state for Mac" : "Save Hacker Atlas",
                SuggestedFileName = $"Hacker Atlas {DateTime.Today:yyyy-MM-dd} {Guid.NewGuid().ToString("N")[..8]}.zip",
                DefaultExtension = "zip",
                FileTypeChoices = [AtlasArchiveType]
            });
            if (item is null) { SetStatus("Atlas export cancelled."); return; }
            var path = item.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local file.");
            var active = atlasCapture;
            var offsets = new Dictionary<string, AtlasPoint>(atlasOffsets);
            var profile = atlasProfile;
            await Task.Run(() =>
            {
                var archive = active.Archive(offsets);
                if (forMac) HackerAtlasArchiveStore.SaveMacState(path, archive, profile, token);
                else HackerAtlasArchiveStore.SaveFile(path, archive, profile);
            }, token);
            SetStatus($"Saved Atlas to {path}");
        });
    }

    private async Task InstallAtlasAsync(HackerAtlasArchive archive, SaveProfileAtlas? profile)
    {
        var loaded = await Task.Run(() =>
        {
            var active = new HackerAtlasCapture(archive, AutoNavigationRunner.ReadHudStencil(options.SupportRoot));
            return (Capture: active, Snapshot: active.Snapshot());
        });
        ReplaceAtlas(loaded.Capture, profile, archive.RoomOffsets, loaded.Snapshot, needsSave: false);
    }

    private void ReplaceAtlas(HackerAtlasCapture capture, SaveProfileAtlas? profile,
        IReadOnlyDictionary<string, AtlasPoint>? offsets, HackerAtlasOutput snapshot, bool needsSave)
    {
        AtlasView.CancelPointer();
        atlasInitialized = true;
        atlasCapture = capture;
        atlasProfile = profile;
        atlasLive = false;
        atlasLastCapture = double.NegativeInfinity;
        atlasOffsets.Clear();
        if (offsets is not null)
            foreach (var (scene, position) in offsets) atlasOffsets.Add(scene, position);
        Volatile.Write(ref atlasObjectives, HackerAtlasObjectives.Default);
        atlasLinks.CancelSelection();
        PublishAtlas(snapshot, needsSave);
        AtlasView.Fit();
    }

    private void RefreshAtlas()
    {
        if (atlasOperation is null && atlasGesture is null && atlasFrameJob is { IsCompleted: true } completed)
        {
            try { PublishAtlasFrame(completed.GetAwaiter().GetResult()); }
            catch (Exception error)
            {
                atlasLive = false;
                SetStatus(error.Message);
            }
            finally { atlasFrameJob = null; }
        }
        if (atlasOperation is null && !ProfileAtlasHeld && stepOwner is null && liveReplayJob is null
            && atlasLive && atlasFrameJob is null && atlasGesture is null
            && gameControls?.IsConnected == true && capture.Frame is not null
            && Volatile.Read(ref latestMatched) is { } match
            && match.Capture.CapturedAt > atlasLastCapture
            && ControlClock() - match.Capture.CapturedAt is >= 0 and <= .5)
        {
            var active = atlasCapture;
            atlasLastCapture = match.Capture.CapturedAt;
            atlasFrameJob = Task.Run(() => active.Append(match));
        }
        if (atlasOperation is null)
        {
            if (atlasAutosave is { IsCompleted: true } saved)
            {
                if (saved.Exception is { } error)
                    SetStatus($"Atlas autosave failed. {error.GetBaseException().Message}");
                atlasAutosave = null;
            }
            if (atlasAutosave is null && atlasGesture is null && atlasRevision != savedAtlasRevision
                && ControlClock() >= nextAtlasAutosave)
            {
                nextAtlasAutosave = ControlClock() + 5;
                atlasAutosave = SaveCurrentAtlasAsync();
            }
        }
        if (workspace == Workspace.Atlas) UpdateAtlasUi();
    }

    private void PublishAtlasFrame(HackerAtlasOutput? output)
    {
        if (output is not null) PublishAtlas(output, needsSave: true);
    }

    private void PublishAtlas(HackerAtlasOutput output, bool needsSave)
    {
        Volatile.Write(ref atlasSnapshot, output);
        atlasLayout = HackerRoomLayout.Make(output.Rooms, output.Connections);
        if (needsSave) atlasRevision++;
        RefreshAtlasRooms();
        PresentAtlas();
    }

    private async Task RunAtlasOperationAsync(string status, Func<CancellationToken, Task> body, bool profileSwitch = false)
    {
        if (atlasOperation is not null || profileAtlasChanging && !profileSwitch) return;
        if (botRun?.Waypoint is not null) StopBotPlayback("Waypoint seek stopped for the Atlas operation.");
        using var cancellation = new CancellationTokenSource();
        atlasOperation = cancellation;
        AtlasView.CancelPointer();
        SetStatus(status);
        UpdateAtlasUi();
        try
        {
            if (atlasAutosave is { } saving)
            {
                atlasAutosave = null;
                await saving;
            }
            if (atlasFrameJob is { } pending)
            {
                atlasFrameJob = null;
                PublishAtlasFrame(await pending);
            }
            await body(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { SetStatus("Atlas operation cancelled."); }
        catch (Exception error)
        {
            atlasCloseQueued = false;
            SetStatus(error.Message);
        }
        finally
        {
            atlasOperation = null;
            UpdateAtlasUi();
        }
        if (atlasCloseQueued) Dispatcher.UIThread.Post(Close);
    }

    private async Task SaveCurrentAtlasAsync()
    {
        var revision = atlasRevision;
        if (revision == savedAtlasRevision) return;
        var active = atlasCapture;
        var offsets = new Dictionary<string, AtlasPoint>(atlasOffsets);
        var profile = atlasProfile;
        await Task.Run(() => WriteCurrentHackerAtlas(active.Archive(offsets), profile));
        savedAtlasRevision = revision;
    }

    private bool FinishAtlasBeforeClose()
    {
        atlasLive = false;
        if (atlasOperation is not null)
        {
            atlasCloseQueued = true;
            return true;
        }
        if (atlasRevision == savedAtlasRevision && atlasFrameJob is null && atlasAutosave is null) return false;
        atlasCloseQueued = true;
        _ = RunAtlasOperationAsync("Saving the current Atlas…", _ => SaveCurrentAtlasAsync());
        return true;
    }

    private void UpdateAtlasUi()
    {
        if (workspace != Workspace.Atlas) return;
        var hasMap = atlasSnapshot?.Rooms.Any(room => room.AtlasTiles.Count > 0) == true;
        var busy = atlasOperation is not null || profileAtlasChanging;
        AtlasOpenButton.IsEnabled = !busy;
        AtlasSaveButton.IsEnabled = AtlasSaveMacButton.IsEnabled = hasMap && !busy;
        HackerStatesButton.IsEnabled = !busy && !playerOpsBusy;
        AtlasLiveButton.Content = busy ? "Cancel operation" : atlasLive ? "Stop mapping" : "Map live";
        AtlasLiveButton.IsEnabled = !profileAtlasChanging && (busy || atlasLive || capture.Frame is not null);
        AtlasRoomPicker.IsEnabled = hasMap && !busy;
        AtlasToolPicker.IsEnabled = hasMap && !busy;
        AtlasUndoButton.IsEnabled = atlasGround.CanUndo && !busy;
        if (atlasTool == AtlasTool.Waypoints) UpdateAtlasWaypointUi(hasMap, busy);
        var mode = busy ? "Working…"
            : atlasLive && gameControls?.IsConnected != true ? "Waiting for the mod receiver"
            : atlasLive && !hasMap ? "Waiting for matching game frames and telemetry"
            : atlasLive ? "Mapping live" : "Offline";
        var roomCount = atlasSnapshot?.RoomCount ?? 0;
        AtlasDetails.Text = $"{mode} · {roomCount} {(roomCount == 1 ? "room" : "rooms")}";
        EmptyViewport.Text = busy ? "Preparing the Atlas…" : "Map a live game or open Atlas evidence";
        EmptyViewport.IsVisible = !hasMap;
    }

    private void FitAtlas(object? sender, RoutedEventArgs args) => AtlasView.Fit();
}
