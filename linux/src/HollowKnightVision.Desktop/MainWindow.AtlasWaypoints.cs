using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private enum WaypointPlacement { Add, Move }
    private sealed record WaypointChoice(AtlasWaypoint Point)
    {
        public override string ToString() => $"{Point.Scene} · {Point.Name}";
    }

    private AtlasWaypointStore atlasWaypointStore = null!;
    private IReadOnlyList<AtlasWaypoint> atlasWaypoints = [];
    private AtlasWaypoint? selectedWaypoint;
    private WaypointPlacement? waypointPlacement;
    private string? waypointIssue;
    private bool loadingWaypointPicker;

    private void ReloadAtlasWaypoints()
    {
        try
        {
            atlasWaypoints = atlasWaypointStore.Load();
            waypointIssue = null;
            UpdateWaypointPicker();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            atlasWaypoints = [];
            UpdateWaypointPicker();
            waypointIssue = $"Unable to open saved waypoints. {error.Message}";
        }
    }

    private void UpdateWaypointPicker(AtlasWaypoint? selected = null)
    {
        var choices = atlasWaypoints.OrderBy(point => point.Scene, StringComparer.Ordinal).ThenBy(point => point.Number)
            .Select(point => new WaypointChoice(point)).ToArray();
        loadingWaypointPicker = true;
        try
        {
            AtlasWaypointPicker.ItemsSource = choices;
            AtlasWaypointPicker.SelectedItem = choices.FirstOrDefault(choice => choice.Point.Id == (selected ?? selectedWaypoint)?.Id);
            selectedWaypoint = (AtlasWaypointPicker.SelectedItem as WaypointChoice)?.Point;
        }
        finally { loadingWaypointPicker = false; }
    }

    private IEnumerable<(AtlasWaypoint Waypoint, AtlasPoint Position)> VisibleAtlasWaypoints()
    {
        foreach (var room in visibleAtlasRooms)
            if (room.Room.TerrainProjection is { IsValid: true } projection)
                foreach (var point in atlasWaypoints.Where(point => point.Scene == room.Room.SceneName))
                    yield return (point, projection.WorldToAtlas(point.World, room.Position));
    }

    private string AtlasWaypointHint() => waypointIssue ?? (waypointPlacement is not null
        ? "Click a floor or its walk path."
        : botRun?.Waypoint is not null ? botRun.Update.StatusAt(ControlClock())
        : "Select a pin or add a waypoint on an authored floor.");

    private void UpdateAtlasWaypointUi(bool hasMap, bool busy)
    {
        var running = botRun?.Waypoint is not null;
        var editable = hasMap && !busy && waypointIssue is null;
        AtlasWaypointPicker.IsEnabled = !busy && atlasWaypoints.Count > 0;
        AtlasAddWaypoint.IsEnabled = editable;
        AtlasMoveWaypoint.IsEnabled = editable && selectedWaypoint is not null;
        AtlasRemoveWaypoint.IsEnabled = !busy && waypointIssue is null && selectedWaypoint is not null;
        AtlasSeekWaypoint.IsEnabled = !running && selectedWaypoint is { } point && CanSeekAtlasWaypoint(point);
        AtlasStopWaypoint.IsEnabled = running;
        AtlasAddWaypoint.Classes.Set("primary", waypointPlacement == WaypointPlacement.Add);
        AtlasMoveWaypoint.Classes.Set("primary", waypointPlacement == WaypointPlacement.Move);
        AtlasEditHint.Text = AtlasWaypointHint();
    }

    private bool CanSeekAtlasWaypoint(AtlasWaypoint point) => !closed && IsActive && workspace == Workspace.Atlas
        && atlasTool == AtlasTool.Waypoints && atlasOperation is null && !ProfileAtlasHeld
        && capture.Sample is { NativeInput: null } && gameControls is { SkillControlsAvailable: true } active
        && (active.CanBeginBotControl || botRun?.Waypoint is not null)
        && !controlsChanging && !recordingChanging && !replayChanging && !transferringLibrary && !BotDemonstrationBusy
        && !preparingFreshBotTrial && trialCheckpointCancellation is null && !playerOpsBusy
        && WaypointMatch(point) is not null;

    private HackerMatchedFrame? WaypointMatch(AtlasWaypoint point)
    {
        var frame = Volatile.Read(ref latestMatched);
        return frame is { Sample.AtlasGameplayActive: true } && frame.Sample.SceneName == point.Scene
            && ControlClock() - frame.Capture.CapturedAt is >= 0 and <= BotRecordingContract.MaximumCaptureAge ? frame : null;
    }

    private void AddAtlasWaypoint(object? sender, RoutedEventArgs args) => ToggleWaypointPlacement(WaypointPlacement.Add);
    private void MoveAtlasWaypoint(object? sender, RoutedEventArgs args) => ToggleWaypointPlacement(WaypointPlacement.Move);

    private void ToggleWaypointPlacement(WaypointPlacement placement)
    {
        waypointPlacement = waypointPlacement == placement ? null : placement;
        UpdateAtlasUi();
    }

    private async void AtlasWaypointChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (loadingWaypointPicker) return;
        selectedWaypoint = (AtlasWaypointPicker.SelectedItem as WaypointChoice)?.Point;
        waypointPlacement = null;
        PresentAtlasOverlay();
        if (selectedWaypoint is { } point && botRun?.Waypoint is { } current && current.Point != point)
            await SeekWaypointAsync(point);
    }

    private async void EditAtlasWaypoint(AtlasPoint point, double tolerance)
    {
        if (waypointPlacement is null)
        {
            var nearest = VisibleAtlasWaypoints().Select(pin => (pin.Waypoint,
                Distance: Math.Pow(pin.Position.X - point.X, 2) + Math.Pow(pin.Position.Y - point.Y, 2)))
                .Where(pin => pin.Distance <= tolerance * tolerance).OrderBy(pin => pin.Distance).FirstOrDefault();
            if (nearest.Waypoint is not null)
                AtlasWaypointPicker.SelectedItem = (AtlasWaypointPicker.ItemsSource as IEnumerable<WaypointChoice>)?
                    .FirstOrDefault(choice => choice.Point == nearest.Waypoint);
            return;
        }
        if (waypointIssue is not null) return;
        if (HitAtlasRoom(point, tolerance) is not { Room.TerrainProjection.IsValid: true } room
            || AtlasWaypoint.SnapToGround(point, tolerance, new(room.Room.SceneName, PathOrigin(room),
                Calibration(room).Scale, Graph(room))) is not { } ground)
        {
            SetStatus("Choose an authored floor or its walk path.");
            return;
        }

        var scene = room.Room.SceneName;
        var updated = atlasWaypoints.ToList();
        AtlasWaypoint destination;
        if (waypointPlacement == WaypointPlacement.Move)
        {
            if (selectedWaypoint is not { } selected || scene != selected.Scene)
            {
                SetStatus("Choose a floor in the waypoint’s room.");
                return;
            }
            destination = selected with { World = ground };
            updated[updated.IndexOf(selected)] = destination;
        }
        else
        {
            var last = updated.Where(saved => saved.Scene == scene).Select(saved => saved.Number).DefaultIfEmpty().Max();
            if (last == int.MaxValue) return;
            destination = new(Guid.NewGuid(), scene, last + 1, ground);
            updated.Add(destination);
        }
        if (!SaveWaypoints(updated, destination)) return;
        SetStatus($"Saved {destination.Name} in {scene}.");
        if (botRun?.Waypoint is not null) await SeekWaypointAsync(destination);
    }

    private bool SaveWaypoints(IReadOnlyList<AtlasWaypoint> updated, AtlasWaypoint? destination = null)
    {
        try { atlasWaypointStore.Update(atlasWaypoints, updated); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            SetStatus(error.Message);
            return false;
        }
        atlasWaypoints = updated;
        waypointPlacement = null;
        UpdateWaypointPicker(destination);
        PresentAtlasOverlay();
        UpdateAtlasUi();
        return true;
    }

    private void RemoveAtlasWaypoint(object? sender, RoutedEventArgs args)
    {
        if (selectedWaypoint is not { } point || !SaveWaypoints(atlasWaypoints.Where(saved => saved.Id != point.Id).ToArray())) return;
        if (botRun?.Waypoint?.Point.Id == point.Id) StopBotPlayback($"Removed {point.Name}.", "waypoint-removed");
        else SetStatus($"Removed {point.Name}.");
    }

    private async void SeekAtlasWaypoint(object? sender, RoutedEventArgs args)
    {
        if (selectedWaypoint is { } point) await SeekWaypointAsync(point);
    }

    private async Task SeekWaypointAsync(AtlasWaypoint point)
    {
        if (botRun?.Waypoint is not null) StopBotPlayback("Waypoint destination changed.", "waypoint-retargeted");
        if (!CanSeekAtlasWaypoint(point) || gameControls is not { } active || capture.Sample is not { } sample
            || WaypointMatch(point) is not { } match)
        {
            SetStatus("Seek needs live modded gameplay in the waypoint’s room and a receiver with skill controls.");
            return;
        }
        waypointPlacement = null;
        await StartBotPlaybackAsync(active, sample.Target, BotCaptureDomain.Hacker,
            waypoint: new(point, match.Sample.SessionId));
    }

    private void StopAtlasWaypoint(object? sender, RoutedEventArgs args)
    {
        if (botRun?.Waypoint is not null) StopBotPlayback("Waypoint seek stopped.", "user-stop");
    }
}
