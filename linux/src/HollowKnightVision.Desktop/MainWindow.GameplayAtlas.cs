using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private GameplayAtlasCapture? gameplayMap;
    private GameplayAtlasReading? gameplayReading;
    private GameplayAtlasMap? displayedGameplayMap;
    private Task<GameplayAtlasReading>? gameplayFrameJob;
    private CancellationTokenSource? gameplayOperation;
    private BgraFrame? gameplayCaptureFrame;
    private double? gameplayCaptureTime;
    private BgraFrame? lastGameplayFrame;
    private long gameplayGeneration;
    private bool gameplayMapping;
    private bool prefersGameplayAtlas;
    private bool gameplayCloseQueued;
    private InputPathRecorder? gameplayRecorder;
    private InputButtons recordedGameplayMovement;
    private BgraFrame? lastRecordedGameplayFrame;
    private bool finishingGameplayRecording;

    private string GameplayRoot => Path.Combine(options.SupportRoot, "gameplay-atlas-v1");
    private string ActiveGameplayWorld => Path.Combine(GameplayRoot, "live-world");
    private string SelectedGameplayWorldFile => Path.Combine(GameplayRoot, "current-world.txt");

    private void InitializeGameplayAtlas()
    {
        GameplayAtlasView.Edit += ChooseGameplayObjective;
    }

    private async void ShowGameplayAtlas(object? sender, RoutedEventArgs args)
    {
        prefersGameplayAtlas = true;
        Show(Workspace.GameplayAtlas);
        if (gameplayMap is not null || gameplayOperation is not null
            || !Directory.Exists(ActiveGameplayWorld) && !File.Exists(SelectedGameplayWorldFile)) return;
        await RunGameplayOperationAsync("Loading the saved Gameplay Atlas…", async token =>
        {
            var map = await Task.Run(() => CreateGameplayMap(SelectedGameplayWorld()), token);
            InstallGameplayMap(map);
            SetStatus("Opened the saved Gameplay Atlas.");
        });
    }

    private GameplayAtlasCapture CreateGameplayMap(string path, Func<BgraFrame, IReadOnlyList<ObjectDetection>>? detect = null) =>
        new(path, options.SupportRoot, detect ?? (frame => Detect(frame, 0).Detections), options.GroundAudits);

    private async void ToggleGameplayMap(object? sender, RoutedEventArgs args)
    {
        if (gameplayOperation is not null) { gameplayOperation.Cancel(); return; }
        if (gameplayMapping)
        {
            gameplayMapping = false;
            RefreshGroundViewer();
            await RunGameplayOperationAsync("Finishing the last measured frame…", async _ =>
            {
                if (options.GroundAudits is { } audits) await audits.DrainAsync();
                if (gameplayRecorder is not null) await SaveGameplayRecordingAsync();
                else SetStatus("Live Gameplay mapping stopped.");
            });
            return;
        }
        if (capture.Frame is null)
        {
            SetStatus("Open a running game and wait for its preview.");
            return;
        }
        await RunGameplayOperationAsync("Starting Gameplay mapping…", async token =>
        {
            if (gameplayMap is null)
                InstallGameplayMap(await Task.Run(() => CreateGameplayMap(SelectedGameplayWorld()), token));
            else
            {
                var active = gameplayMap;
                await Task.Run(() => active.ReloadStencils(options.SupportRoot), token);
            }
            token.ThrowIfCancellationRequested();
            gameplayGeneration++;
            lastGameplayFrame = null;
            gameplayMapping = true;
            RefreshGroundViewer();
            SetStatus("Gameplay mapping is on. Explore in the Hollow Knight window.");
        });
    }

    private void RefreshGameplayAtlas(BgraFrame? current, InputButtons? nativeMovement)
    {
        if (!ReferenceEquals(gameplayCaptureFrame, current))
        {
            gameplayCaptureFrame = current;
            gameplayCaptureTime = current is null ? null : FrameTimestamp(current);
        }
        var captureTime = gameplayCaptureTime is { } time && ControlClock() - time <= 1 ? time : (double?)null;
        var forwarded = gameControls?.CaptureMovement();
        var movement = nativeMovement is { } physical ? physical | (forwarded ?? InputButtons.None) : forwarded;
        if (gameplayOperation is null && gameplayFrameJob is { IsCompleted: true } finished)
        {
            try { PublishGameplayReading(finished.GetAwaiter().GetResult()); }
            catch (Exception error)
            {
                gameplayMapping = false;
                SetStatus(error.Message);
            }
            finally { gameplayFrameJob = null; }
        }
        if (current is null && lastGameplayFrame is not null)
        {
            gameplayGeneration++;
            lastGameplayFrame = null;
        }
        if (!ProfileAtlasHeld && stepOwner is null && liveReplayJob is null)
            CaptureGameplayRecording(current, captureTime, movement);
        if (gameplayOperation is null && !ProfileAtlasHeld && stepOwner is null && liveReplayJob is null
            && gameplayMapping && gameplayMap is { } active
            && gameplayFrameJob is null && current is not null && current != lastGameplayFrame
            && captureTime is { } timestamp)
        {
            lastGameplayFrame = current;
            var currentGeneration = gameplayGeneration;
            gameplayFrameJob = Task.Run(() => active.Observe(current, timestamp, currentGeneration, movement));
        }
        UpdateGameplayAtlasUi();
    }

    private void InstallGameplayMap(GameplayAtlasCapture map)
    {
        gameplayMap = map;
        gameplayReading = null;
        displayedGameplayMap = null;
        lastGameplayFrame = null;
        PresentGameplayMap(map.Map);
        GameplayAtlasView.Fit();
    }

    private void PublishGameplayReading(GameplayAtlasReading reading)
    {
        if (reading.Paths is { } updated && gameplayReading?.Paths is { } previous)
            reading = reading with { Paths = updated.PreserveNewerSelection(previous) };
        gameplayReading = reading;
        PresentGameplayMap(reading.Map);
    }

    private void PresentGameplayMap(GameplayAtlasMap map)
    {
        if (!ReferenceEquals(displayedGameplayMap, map))
        {
            displayedGameplayMap = map;
            var size = map.TileSize;
            var layers = map.Tiles.Select(tile =>
            {
                var key = ((long)tile.Coordinate.X << 32) | (uint)tile.Coordinate.Y;
                // The mosaic indexes tiles down from the world origin, while the map view uses Y-up positions.
                return new AtlasMapTile(Guid.Empty, key,
                    new((double)tile.Coordinate.X * size, -((double)tile.Coordinate.Y + 1) * size, size, size), tile.Frame);
            }).ToArray();
            GameplayAtlasView.SetMap(layers, []);
        }

        var lines = new List<AtlasMapLine>();
        var marks = new List<AtlasMapMark>();
        if (GameplayShowGround.IsChecked == true)
        {
            lines.AddRange(map.Geometry.DisplayLines.Select(line => new AtlasMapLine(line.AtlasStart, line.AtlasEnd, FloorPen)));
            lines.AddRange(map.Geometry.Placement.Doorways.Select(line => new AtlasMapLine(line.Start, line.End, DoorPen)));
        }
        if (gameplayReading?.Paths is { } paths)
        {
            if (GameplayShowPaths.IsChecked == true)
            {
                foreach (var stroke in paths.Strokes)
                    lines.Add(new(Point(stroke.A), Point(stroke.B), stroke.Kind switch
                    {
                        AtlasPathKind.Jump => JumpPen,
                        AtlasPathKind.DoubleJump => DoubleJumpPen,
                        AtlasPathKind.Drop => DropPen,
                        _ => WalkPen
                    }));
                var route = paths.SelectedRoute;
                for (var i = 1; i < route.Count; i++) lines.Add(new(Point(route[i - 1]), Point(route[i]), SelectedTerrainPen));
                if (paths.SelectedObjective is { } objective) marks.Add(new(Point(objective), Brushes.Gold, 5));
            }
            if (paths.Feet is { } knight)
            {
                marks.Add(new(Point(knight), Brushes.White, 4));
                if (GameplayFollowKnight.IsChecked == true && workspace == Workspace.GameplayAtlas)
                    GameplayAtlasView.Center(Point(knight));
            }
        }
        GameplayAtlasView.SetOverlay(lines, marks);
        RefreshGroundViewer();

        static AtlasPoint Point(AtlasPathPoint point) => new(point.X, point.Y);
    }

    private void FitGameplayMap(object? sender, RoutedEventArgs args) => GameplayAtlasView.Fit();

    private void GameplayOverlayChanged(object? sender, RoutedEventArgs args)
    {
        if (GameplayAtlasView is null || GameplayChooseTarget is null) return;
        GameplayAtlasView.PanOnLeft = GameplayChooseTarget.IsChecked != true;
        if (GameplayChooseTarget.IsChecked == true && GameplayShowPaths.IsChecked != true)
            GameplayShowPaths.IsChecked = true;
        if (displayedGameplayMap is { } map) PresentGameplayMap(map);
    }

    private bool ChooseGameplayObjective(GroundTruthPointerPhase phase, AtlasPoint point, double tolerance)
    {
        if (phase == GroundTruthPointerPhase.Began && gameplayMap is { } map
            && gameplayReading is { Paths: { } view } reading && map.SelectObjective(view, point, tolerance) is { } update)
        {
            gameplayReading = reading with { Paths = update };
            PresentGameplayMap(reading.Map);
        }
        return false;
    }

    private async void OpenGameplayMap(object? sender, RoutedEventArgs args)
    {
        if (gameplayOperation is not null || gameplayRecorder is not null || finishingGameplayRecording) return;
        await RunGameplayOperationAsync("Opening a saved Gameplay world…", async token =>
        {
            using var item = (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Open a Gameplay Atlas world"
            })).SingleOrDefault();
            if (item is null) { SetStatus("Gameplay world open cancelled."); return; }
            var folder = item.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local world directory.");
            var source = GameplayWorldSource(folder);
            var destination = NewGameplayWorld("imported");
            var current = gameplayMap?.WorldDirectory ?? SelectedGameplayWorld();
            var imported = await Task.Run(() =>
            {
                GameplayAtlasCapture.CopyWorld(source, destination, token);
                SaveProfileAtlas.Read(current)?.Write(destination);
                var map = CreateGameplayMap(destination);
                RememberGameplayWorld(destination);
                return map;
            }, token);
            gameplayMapping = false;
            InstallGameplayMap(imported);
            SetStatus($"Opened the Gameplay Atlas from {Path.GetFileName(folder)}.");
        });
    }

    private async void ExportGameplayMap(object? sender, RoutedEventArgs args)
    {
        if (gameplayOperation is not null || gameplayMap is not { Map.Tiles.Count: > 0 } map) return;
        await RunGameplayOperationAsync("Saving a copy of the Gameplay world…", async token =>
        {
            using var item = (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose where to save the Gameplay Atlas"
            })).SingleOrDefault();
            if (item is null) { SetStatus("Gameplay Atlas export cancelled."); return; }
            var folder = item.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local destination directory.");
            var output = Path.Combine(folder, $"Gameplay Atlas {DateTime.Today:yyyy-MM-dd} {Guid.NewGuid().ToString("N")[..8]}");
            var path = await Task.Run(() => GameplayAtlasCapture.CopyWorld(map.WorldDirectory, output, token), token);
            SetStatus($"Saved Gameplay Atlas to {path}");
        });
    }

    private async void RebuildGameplayMap(object? sender, RoutedEventArgs args)
    {
        if (gameplayOperation is not null || gameplayRecorder is not null || finishingGameplayRecording) return;
        await RunGameplayOperationAsync("Opening a Gameplay recording…", async token =>
        {
            using var item = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Rebuild a Gameplay Atlas from a recording",
                FileTypeFilter = [new FilePickerFileType("Recorded input path") { Patterns = ["*.json"] }]
            })).SingleOrDefault();
            if (item is null) { SetStatus("Gameplay Atlas rebuild cancelled."); return; }
            var input = item.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local recording.");
            var destination = NewGameplayWorld("replayed");
            var current = gameplayMap?.WorldDirectory ?? SelectedGameplayWorld();
            SetStatus("Replaying the archived images through the Gameplay tracker…");
            var rebuilt = await Task.Run(() =>
            {
                try
                {
                    var map = GameplayAtlasCapture.Rebuild(input, destination, options.SupportRoot,
                        frame => Detect(frame, 0).Detections, token);
                    SaveProfileAtlas.Read(current)?.Write(destination);
                    RememberGameplayWorld(destination);
                    return map;
                }
                catch
                {
                    try { Directory.Delete(destination, recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    throw;
                }
            }, token);
            gameplayMapping = false;
            InstallGameplayMap(rebuilt);
            SetStatus($"Rebuilt the Gameplay Atlas in {destination}");
        });
    }

    private string NewGameplayWorld(string name) => Path.Combine(GameplayRoot, $"{name}-{Guid.NewGuid():N}");

    private string SelectedGameplayWorld()
    {
        if (!File.Exists(SelectedGameplayWorldFile)) return ActiveGameplayWorld;
        var name = File.ReadAllText(SelectedGameplayWorldFile).Trim();
        var parts = name.Split('-', 2);
        if (name != "live-world" && (parts is not ["imported" or "replayed" or "reset" or "restored", var id] || !Guid.TryParseExact(id, "N", out _)))
            throw new InvalidDataException("The saved Gameplay world selection is invalid.");
        var path = Path.Combine(GameplayRoot, name);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("The selected Gameplay world directory is missing.");
        return path;
    }

    private void RememberGameplayWorld(string world)
    {
        var temporary = SelectedGameplayWorldFile + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, Path.GetFileName(world));
            File.Move(temporary, SelectedGameplayWorldFile, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async void ToggleGameplayRecording(object? sender, RoutedEventArgs args)
    {
        if (finishingGameplayRecording) return;
        if (gameplayRecorder is not null)
        {
            try { await SaveGameplayRecordingAsync(); }
            catch (Exception error) { SetStatus(error.Message); }
            if (gameplayCloseQueued) Close();
            return;
        }
        if (!gameplayMapping || capture.Frame is null) return;
        var recorder = new InputPathRecorder(options.BuildInfo, platform: "linux");
        var metadata = new Dictionary<string, string> { ["playbackMode"] = "visual-route" };
        if (options.GroundAudits?.RecordsRawFrames == true) metadata["rawGroundAudit"] = "true";
        if (!recorder.Start(ControlClock(), DateTimeOffset.UtcNow,
            metadata: metadata,
            visualArchiveRoot: pathStore.RootDirectory)) return;
        gameplayRecorder = recorder;
        recordedGameplayMovement = InputButtons.None;
        lastRecordedGameplayFrame = null;
        SetStatus("Recording Gameplay frames and movement. Use the game window to play.");
    }

    private void CaptureGameplayRecording(BgraFrame? frame, double? captureTime, InputButtons? movement)
    {
        if (gameplayRecorder is not { } recorder) return;
        var timestamp = frame is null ? ControlClock() : captureTime;
        if (timestamp is not { } time || recorder.Recording is not { } recording || time < recording.StartedAt) return;
        var buttons = movement ?? InputButtons.None;
        if (buttons != recordedGameplayMovement)
        {
            foreach (var button in Enum.GetValues<RecordedGameButton>())
            {
                var bit = button.ToInputButton();
                if ((buttons & bit) != (recordedGameplayMovement & bit))
                    recorder.RecordInput(button, (buttons & bit) != 0, time);
            }
            recordedGameplayMovement = buttons;
        }
        if (frame is not null && frame != lastRecordedGameplayFrame)
        {
            lastRecordedGameplayFrame = frame;
            recorder.RecordVisualFrame(frame, time, time, (ulong)gameplayGeneration, RenderedFrameMarker.Decode(frame));
        }
    }

    private async Task SaveGameplayRecordingAsync()
    {
        if (gameplayRecorder is not { } recorder) return;
        gameplayRecorder = null;
        finishingGameplayRecording = true;
        try
        {
            if (await recorder.StopAsync(ControlClock()) is not { } path) return;
            var filename = await Task.Run(() => pathStore.Save(path));
            if (workspace == Workspace.Controls) RefreshPaths(filename);
            SetStatus($"Saved Gameplay recording to {filename}");
        }
        finally { finishingGameplayRecording = false; }
    }

    private async Task RunGameplayOperationAsync(string message, Func<CancellationToken, Task> body, bool profileSwitch = false)
    {
        if (gameplayOperation is not null || profileAtlasChanging && !profileSwitch) return;
        using var cancellation = new CancellationTokenSource();
        gameplayOperation = cancellation;
        SetStatus(message);
        UpdateGameplayAtlasUi();
        try
        {
            if (gameplayFrameJob is { } pending)
            {
                gameplayFrameJob = null;
                try { PublishGameplayReading(await pending); }
                catch
                {
                    gameplayMapping = false;
                    throw;
                }
            }
            await body(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetStatus("Gameplay Atlas operation cancelled.");
        }
        catch (Exception error)
        {
            SetStatus(error.Message);
        }
        finally
        {
            gameplayOperation = null;
            UpdateGameplayAtlasUi();
        }
        if (gameplayCloseQueued) Dispatcher.UIThread.Post(Close);
    }

    private bool FinishGameplayMapBeforeClose()
    {
        gameplayMapping = false;
        if (gameplayOperation is { } operation)
        {
            gameplayCloseQueued = true;
            operation.Cancel();
            return true;
        }
        if (finishingGameplayRecording)
        {
            gameplayCloseQueued = true;
            return true;
        }
        if (gameplayFrameJob is null && gameplayRecorder is null
            && options.GroundAudits?.DrainAsync().IsCompleted != false) return false;
        gameplayCloseQueued = true;
        _ = RunGameplayOperationAsync("Finishing Gameplay Atlas storage…", async _ =>
        {
            if (options.GroundAudits is { } audits) await audits.DrainAsync();
            await SaveGameplayRecordingAsync();
        });
        return true;
    }

    private void UpdateGameplayAtlasUi()
    {
        if (workspace != Workspace.GameplayAtlas) return;
        var busy = gameplayOperation is not null || profileAtlasChanging;
        var hasMap = displayedGameplayMap?.Tiles.Count > 0;
        var activity = busy ? "Working…" : gameplayMapping
            ? capture.Frame is null ? "Waiting for Hollow Knight" : gameplayReading?.Status ?? "Waiting for measured ground"
            : "Offline";
        GameplayAtlasDetails.Text = $"{activity} · {displayedGameplayMap?.PlacedFrames ?? 0} placed frames";
        GameplayMapButton.Content = busy ? "Cancel operation" : gameplayMapping ? "Stop mapping" : "Map live";
        GameplayMapButton.IsEnabled = !profileAtlasChanging && (busy || gameplayMapping || capture.Frame is not null);
        GameplayOpenButton.IsEnabled = GameplayReplayButton.IsEnabled = !busy
            && gameplayRecorder is null && !finishingGameplayRecording;
        GameplayStatesButton.IsEnabled = GameplayOpenButton.IsEnabled && !playerOpsBusy;
        GameplayExportButton.IsEnabled = hasMap && !busy;
        GameplayRecordButton.Content = finishingGameplayRecording ? "Saving route…"
            : gameplayRecorder is null ? "Record route" : "Stop recording";
        GameplayRecordButton.IsEnabled = !busy && !finishingGameplayRecording
            && (gameplayRecorder is not null || gameplayMapping && capture.Frame is not null);
        GameplayChooseTarget.IsEnabled = gameplayReading?.Paths is not null && !busy;
        EmptyViewport.Text = gameplayMapping
            ? "Waiting for a verified Gameplay position"
            : "Map a live game or open a saved Gameplay world";
        EmptyViewport.IsVisible = !hasMap;
    }
}
