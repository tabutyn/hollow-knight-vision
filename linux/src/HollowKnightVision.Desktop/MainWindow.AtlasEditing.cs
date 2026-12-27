using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private enum AtlasTool { Pan, Terrain, Paths, Objective, MoveRoom, Waypoints }
    private sealed record AtlasGesture(AtlasMapRoom Room, AtlasPoint Start, AtlasPoint Offset, bool MovingRoom);
    private sealed record GraphCache(GroundTruthLineDocument Document, AtlasPathCalibration Calibration, int Revision,
        AtlasPlatformGraph Graph);

    private static readonly Pen FloorPen = new(Brushes.MediumSpringGreen, 2);
    private static readonly Pen ExcludedPen = new(Brushes.IndianRed, 2, DashStyle.Dash);
    private static readonly Pen DoorPen = new(Brushes.DeepSkyBlue, 2);
    private static readonly Pen SpikePen = new(Brushes.Orange, 2);
    private static readonly Pen SelectedTerrainPen = new(Brushes.White, 2);
    private static readonly Pen WalkPen = new(Brushes.LightSkyBlue, 1.5);
    private static readonly Pen JumpPen = new(Brushes.Gold, 2, DashStyle.Dash);
    private static readonly Pen DoubleJumpPen = new(Brushes.Orchid, 2, DashStyle.Dash);
    private static readonly Pen DropPen = new(Brushes.LightSteelBlue, 1.5, DashStyle.Dot);
    private static readonly Pen ConnectionPen = new(Brushes.SlateGray, 1.5, DashStyle.Dash);

    private GroundTruthLabelController atlasGround = null!;
    private AtlasPathLinkStore atlasLinks = null!;
    private HackerAtlasObjectives atlasObjectives = HackerAtlasObjectives.Default;
    private readonly Dictionary<string, GraphCache> atlasGraphs = new(StringComparer.Ordinal);
    private static readonly Choice[] TerrainModes =
    [
        new("Add", "Draw"), new("Modify", "Adjust"), new("Delete", "Erase"), new("Negative", "Exclude")
    ];
    private IReadOnlyList<AtlasMapRoom> visibleAtlasRooms = [];
    private AtlasGesture? atlasGesture;
    private bool atlasLabelsReadable;
    private bool changingAtlasRooms;
    private AtlasTool atlasTool;

    private void InitializeAtlasEditing()
    {
        atlasGround = new(new GroundTruthLineStore(Path.Combine(options.SupportRoot, GroundTruthLineStore.Filename)));
        atlasLabelsReadable = atlasGround.Error is null;
        atlasLinks = new(Path.Combine(options.SupportRoot, AtlasPathLinkStore.Filename));
        atlasWaypointStore = new(Path.Combine(options.SupportRoot, AtlasWaypointStore.Filename));
        ReloadAtlasWaypoints();
        AtlasView.Edit += EditAtlas;
        AtlasView.CancelEdit += CancelAtlasEdit;
        AtlasView.EditUndo += () => UndoAtlasTerrain(null, new RoutedEventArgs());
        AtlasToolPicker.ItemsSource = new Choice[]
        {
            new(nameof(AtlasTool.Pan), "Pan map"), new(nameof(AtlasTool.Terrain), "Edit terrain"),
            new(nameof(AtlasTool.Paths), "Edit path links"), new(nameof(AtlasTool.Objective), "Set objective"),
            new(nameof(AtlasTool.MoveRoom), "Move room"), new(nameof(AtlasTool.Waypoints), "Waypoints")
        };
        AtlasTerrainPicker.ItemsSource = new Choice[]
        {
            new("Ground", "Floor"), new("Wall", "Wall"), new("Spike", "Spikes"), new("Door", "Door")
        };
        AtlasTerrainMode.ItemsSource = TerrainModes;
        AtlasLinkPicker.ItemsSource = new Choice[]
        {
            new("Jump", "Jump link"), new("DoubleJump", "Double jump link"), new("Delete", "Erase link")
        };
        AtlasTerrainMode.SelectedIndex = AtlasTerrainPicker.SelectedIndex = AtlasLinkPicker.SelectedIndex = 0;
        AtlasToolPicker.SelectedIndex = 0;
    }

    private void ReloadImportedAtlasEditing()
    {
        AtlasView.CancelPointer();
        var ground = new GroundTruthLabelController(new GroundTruthLineStore(
            Path.Combine(options.SupportRoot, GroundTruthLineStore.Filename)));
        if (!ground.Document.Equals(atlasGround.Document) || ground.Error != atlasGround.Error)
        {
            atlasGround = ground;
            atlasLabelsReadable = ground.Error is null;
        }
        atlasLinks = new(Path.Combine(options.SupportRoot, AtlasPathLinkStore.Filename));
        atlasGraphs.Clear();
        ApplyAtlasTool();
    }

    private void RefreshAtlasRooms()
    {
        var current = AtlasRoomPicker.SelectedItem as Choice;
        var scenes = atlasSnapshot?.Rooms.Where(room => room.AtlasTiles.Count > 0).Select(room => room.SceneName).ToArray() ?? [];
        var choices = Enumerable.Repeat(new Choice("", "All rooms"), 1)
            .Concat(scenes.Select(scene => new Choice(scene, scene))).ToArray();
        if (AtlasRoomPicker.ItemsSource is IEnumerable<Choice> existing && existing.SequenceEqual(choices)) return;
        changingAtlasRooms = true;
        try
        {
            AtlasRoomPicker.ItemsSource = choices;
            AtlasRoomPicker.SelectedItem = choices.FirstOrDefault(choice => choice.Id == current?.Id) ?? choices[0];
        }
        finally { changingAtlasRooms = false; }
    }

    private void AtlasRoomChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (changingAtlasRooms || atlasGround is null) return;
        AtlasView.CancelPointer();
        atlasLinks.CancelSelection();
        PresentAtlas();
        AtlasView.Fit();
    }

    private void AtlasToolChanged(object? sender, SelectionChangedEventArgs args) => ApplyAtlasTool();

    private void ApplyAtlasTool()
    {
        if (atlasGround is null) return;
        AtlasView.CancelPointer();
        atlasLinks.CancelSelection();
        atlasTool = AtlasToolPicker.SelectedItem is Choice tool ? Enum.Parse<AtlasTool>(tool.Id) : AtlasTool.Pan;
        if (AtlasTerrainPicker.SelectedItem is Choice terrain)
        {
            atlasGround.Tool = Enum.Parse<GroundTruthTerrainTool>(terrain.Id);
            var modes = atlasGround.Tool == GroundTruthTerrainTool.Ground ? TerrainModes : TerrainModes[..3];
            if (AtlasTerrainMode.ItemsSource is not IEnumerable<Choice> existing || !existing.SequenceEqual(modes))
            {
                var modeId = (AtlasTerrainMode.SelectedItem as Choice)?.Id;
                AtlasTerrainMode.ItemsSource = modes;
                AtlasTerrainMode.SelectedItem = modes.FirstOrDefault(mode => mode.Id == modeId) ?? modes[0];
            }
        }
        if (AtlasTerrainMode.SelectedItem is Choice mode) atlasGround.Mode = Enum.Parse<GroundTruthEditingMode>(mode.Id);
        AtlasView.PanOnLeft = atlasTool == AtlasTool.Pan;
        AtlasTerrainTools.IsVisible = atlasTool == AtlasTool.Terrain;
        AtlasLinkPicker.IsVisible = atlasTool == AtlasTool.Paths;
        AtlasWaypointTools.IsVisible = atlasTool == AtlasTool.Waypoints;
        if (atlasTool is AtlasTool.Paths or AtlasTool.Objective or AtlasTool.Waypoints) AtlasPaths.IsChecked = true;
        if (atlasTool != AtlasTool.Waypoints)
        {
            waypointPlacement = null;
            if (botRun?.Waypoint is not null) StopBotPlayback("Waypoint seek stopped.", "user-stop");
        }
        PresentAtlasOverlay();
    }

    private void AtlasOverlayChanged(object? sender, RoutedEventArgs args)
    {
        if (atlasGround is not null) PresentAtlasOverlay();
    }

    private void PresentAtlas()
    {
        var scene = (AtlasRoomPicker.SelectedItem as Choice)?.Id;
        var rooms = atlasSnapshot?.Rooms ?? [];
        visibleAtlasRooms = rooms
            .Where(room => room.AtlasTiles.Count > 0 && (string.IsNullOrEmpty(scene) || scene == room.SceneName))
            .Select(room => new AtlasMapRoom(room, RoomPosition(room))).ToArray();
        AtlasView.SetMap(visibleAtlasRooms);
        PresentAtlasOverlay();
    }

    private AtlasPoint RoomPosition(HackerAtlasRoom room)
    {
        var position = atlasLayout.Positions.GetValueOrDefault(room.Id, room.Position);
        var offset = atlasOffsets.GetValueOrDefault(room.SceneName);
        return new(position.X + offset.X, position.Y + offset.Y);
    }

    private void PresentAtlasOverlay()
    {
        var lines = new List<AtlasMapLine>();
        var marks = new List<AtlasMapMark>();
        var byId = visibleAtlasRooms.ToDictionary(room => room.Room.Id);
        foreach (var edge in atlasSnapshot?.Connections ?? [])
        {
            if (byId.TryGetValue(edge.FromRoomId, out var a) && byId.TryGetValue(edge.ToRoomId, out var b))
                lines.Add(new(EdgePoint(a, edge.FromSide, edge.FromCoordinate),
                    EdgePoint(b, edge.ToSide, edge.ToCoordinate), ConnectionPen));
        }

        var authored = atlasGround.VisibleLines.ToLookup(line => line.SceneName, StringComparer.Ordinal);
        var showPaths = AtlasPaths.IsChecked == true;
        if (atlasTool == AtlasTool.Waypoints)
            foreach (var (waypoint, position) in VisibleAtlasWaypoints())
                marks.Add(new(position, waypoint.Id == selectedWaypoint?.Id ? Brushes.Gold : Brushes.MediumSlateBlue,
                    10, waypoint.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        foreach (var room in visibleAtlasRooms)
        {
            if (room.Room.TerrainProjection is not { IsValid: true } projection) continue;
            foreach (var line in authored[room.Room.SceneName])
            {
                var start = projection.WorldToAtlas(line.Start, room.Position);
                var end = projection.WorldToAtlas(line.End, room.Position);
                var pen = GroundTruthLineProjection.OverlayKind(line, atlasGround.SelectedId) switch
                {
                    GroundTruthOverlayLineKind.SelectedGroundTruth => SelectedTerrainPen,
                    GroundTruthOverlayLineKind.NegativeGroundTruth => ExcludedPen,
                    GroundTruthOverlayLineKind.DoorGroundTruth => DoorPen,
                    GroundTruthOverlayLineKind.SpikeGroundTruth => SpikePen,
                    _ => FloorPen
                };
                lines.Add(new(start, end, pen));
                if (line.Id == atlasGround.SelectedId && atlasTool == AtlasTool.Terrain)
                {
                    marks.Add(new(start, Brushes.White, 3));
                    marks.Add(new(end, Brushes.White, 3));
                }
            }
            if (!showPaths) continue;
            var graph = Graph(room);
            var offset = PathOrigin(room);
            foreach (var stroke in graph.Strokes)
            {
                var pen = stroke.Kind switch
                {
                    AtlasPathKind.Jump => JumpPen,
                    AtlasPathKind.DoubleJump => DoubleJumpPen,
                    AtlasPathKind.Drop => DropPen,
                    _ => WalkPen
                };
                lines.Add(new(Offset(stroke.A, offset), Offset(stroke.B, offset), pen));
            }
            var placement = new HackerObjectivePlacement(room.Room.SceneName, offset, projection.PixelsPerWorldUnit, graph);
            if (atlasObjectives.Target(placement) is { } objective)
                marks.Add(new(Offset(objective, offset), Brushes.Gold, 5));
            if (atlasLinks.Selection is { } selected && selected.Room == Calibration(room).Room)
                marks.Add(new(Offset(selected.Point with { Y = selected.Point.Y + graph.KnightHeight }, offset), Brushes.White, 4));
        }
        AtlasView.SetOverlay(lines, marks);
        RefreshGroundViewer();
        AtlasEditHint.Text = atlasTool switch
        {
            AtlasTool.Terrain => "Drag to draw or adjust. Use Ctrl+Z to undo terrain edits.",
            AtlasTool.Paths when atlasLinks.Selection is not null => "Select the second floor.",
            AtlasTool.Paths => "Select two floors for a link. Choose Erase link to remove one.",
            AtlasTool.Objective => "Click a path to set the Hacker bot’s objective.",
            AtlasTool.Waypoints => AtlasWaypointHint(),
            AtlasTool.MoveRoom => "Drag a room to adjust its placement.",
            _ => "Drag to pan. Scroll to zoom."
        };
    }

    private AtlasPlatformGraph Graph(AtlasMapRoom room)
    {
        var scene = room.Room.SceneName;
        var calibration = Calibration(room);
        atlasGraphs.TryGetValue(scene, out var cached);
        if (cached is not null && ReferenceEquals(cached.Document, atlasGround.Document)
            && cached.Calibration == calibration && cached.Revision == atlasLinks.Revision) return cached.Graph;
        var graph = AuthoredAtlasGraph.Build(atlasGround.Document, calibration, atlasLinks, cached?.Graph);
        atlasGraphs[scene] = new(atlasGround.Document, calibration, atlasLinks.Revision, graph);
        return graph;
    }

    private static AtlasPathCalibration Calibration(AtlasMapRoom room) =>
        new(room.Room.Id.ToString("D").ToUpperInvariant(), room.Room.SceneName, default,
            room.Room.TerrainProjection!.PixelsPerWorldUnit);

    private static AtlasPoint PathOrigin(AtlasMapRoom room) =>
        new(room.Position.X + room.Room.TerrainProjection!.LocalOrigin.X,
            room.Position.Y + room.Room.TerrainProjection!.LocalOrigin.Y);

    private static AtlasPoint Offset(AtlasPathPoint point, AtlasPoint origin) => new(point.X + origin.X, point.Y + origin.Y);

    private static AtlasPoint EdgePoint(AtlasMapRoom room, HackerRoomSide side, double coordinate) => side switch
    {
        HackerRoomSide.Left => new(room.Bounds.MinX, room.Position.Y + Math.Clamp(coordinate, room.Room.Bounds.MinY, room.Room.Bounds.MaxY)),
        HackerRoomSide.Right => new(room.Bounds.MaxX, room.Position.Y + Math.Clamp(coordinate, room.Room.Bounds.MinY, room.Room.Bounds.MaxY)),
        HackerRoomSide.Bottom => new(room.Position.X + Math.Clamp(coordinate, room.Room.Bounds.MinX, room.Room.Bounds.MaxX), room.Bounds.MinY),
        _ => new(room.Position.X + Math.Clamp(coordinate, room.Room.Bounds.MinX, room.Room.Bounds.MaxX), room.Bounds.MaxY)
    };

    private bool EditAtlas(GroundTruthPointerPhase phase, AtlasPoint point, double tolerance)
    {
        if (atlasOperation is not null) return false;
        if (phase == GroundTruthPointerPhase.Began)
        {
            if (atlasTool == AtlasTool.Paths) { EditAtlasLink(point, tolerance); return false; }
            if (atlasTool == AtlasTool.Objective) { EditAtlasObjective(point, tolerance); return false; }
            if (atlasTool == AtlasTool.Waypoints) { EditAtlasWaypoint(point, tolerance); return false; }
            if (atlasTool == AtlasTool.Terrain && !atlasLabelsReadable)
            {
                SetStatus(atlasGround.Error ?? "The terrain file cannot be loaded.");
                return false;
            }
            if (HitAtlasRoom(point, tolerance) is not { } room) return false;
            var moving = atlasTool == AtlasTool.MoveRoom;
            atlasGesture = new(room, point, atlasOffsets.GetValueOrDefault(room.Room.SceneName), moving);
        }
        if (atlasGesture is not { } gesture) return false;
        var scene = gesture.Room.Room.SceneName;
        if (gesture.MovingRoom)
        {
            atlasOffsets[scene] = new(gesture.Offset.X + point.X - gesture.Start.X, gesture.Offset.Y + point.Y - gesture.Start.Y);
            if (phase == GroundTruthPointerPhase.Ended && atlasOffsets[scene] != gesture.Offset)
                atlasRevision++;
        }
        else if (gesture.Room.Room.TerrainProjection is { IsValid: true } projection)
        {
            var before = atlasGround.Document;
            var world = projection.AtlasToWorld(point, gesture.Room.Position);
            atlasGround.HandleWorld(phase, world, tolerance, scene, projection.PixelsPerWorldUnit);
            if (phase == GroundTruthPointerPhase.Ended)
            {
                if (atlasGround.Error is { } error) SetStatus(error);
                else if (!ReferenceEquals(before, atlasGround.Document)) SetStatus($"Saved terrain for {scene}.");
            }
        }
        if (phase == GroundTruthPointerPhase.Ended) atlasGesture = null;
        if (gesture.MovingRoom) PresentAtlas();
        else PresentAtlasOverlay();
        return true;
    }

    private AtlasMapRoom? HitAtlasRoom(AtlasPoint point, double tolerance)
    {
        if (atlasTool == AtlasTool.Terrain)
        {
            var ranked = visibleAtlasRooms.Select(room =>
                (Room: room, Rank: room.Room.TerrainProjection is { IsValid: true } projection
                    ? atlasGround.RoomHitRank(projection.AtlasToWorld(point, room.Position), tolerance,
                        room.Room.SceneName, projection.PixelsPerWorldUnit) : null))
                .Where(hit => hit.Rank.HasValue).OrderBy(hit => hit.Rank).FirstOrDefault();
            if (ranked.Room is not null) return ranked.Room;
            if ((AtlasRoomPicker.SelectedItem as Choice)?.Id is { Length: > 0 }
                && visibleAtlasRooms is [var selected] && selected.Room.TerrainProjection is { IsValid: true })
                return selected;
        }
        return visibleAtlasRooms.Where(room => point.X >= room.Bounds.MinX - tolerance && point.X <= room.Bounds.MaxX + tolerance
            && point.Y >= room.Bounds.MinY - tolerance && point.Y <= room.Bounds.MaxY + tolerance)
            .MinBy(room => room.Bounds.Width * room.Bounds.Height);
    }

    private void EditAtlasLink(AtlasPoint point, double tolerance)
    {
        if (AtlasLinkPicker.SelectedItem is not Choice choice || tolerance is not (> 0 and <= 10_000)) return;
        var tool = Enum.Parse<AtlasPathEditTool>(choice.Id);
        var distance = Math.Max(1, (int)Math.Ceiling(tolerance));
        AtlasMapRoom? target = null;
        AtlasPathPoint hit = default;
        foreach (var room in visibleAtlasRooms.Where(room => room.Room.TerrainProjection is { IsValid: true }))
        {
            var origin = PathOrigin(room);
            if (!AtlasPathPoint.TryQuantize(point.X - origin.X, point.Y - origin.Y, out var local)
                || atlasLinks.HitDistance(Graph(room), local, Calibration(room), tool) is not { } rank
                || rank > distance) continue;
            distance = rank;
            target = room;
            hit = local;
        }
        if (target is null) return;
        if (atlasLinks.Click(Graph(target), hit, Math.Max(1, (int)Math.Ceiling(tolerance)), Calibration(target), tool))
            SetStatus($"Saved path links for {target.Room.SceneName}.");
        if (atlasLinks.Issue is { } issue) SetStatus(issue);
        PresentAtlasOverlay();
    }

    private void EditAtlasObjective(AtlasPoint point, double tolerance)
    {
        var placements = visibleAtlasRooms.Where(room => room.Room.TerrainProjection is { IsValid: true })
            .Select(room => new HackerObjectivePlacement(room.Room.SceneName, PathOrigin(room),
                Calibration(room).Scale, Graph(room))).ToArray();
        if (atlasObjectives.Select(point, tolerance, placements) is not { } next) return;
        Volatile.Write(ref atlasObjectives, next);
        SetStatus("Updated the Hacker bot’s objective.");
        PresentAtlasOverlay();
    }

    private void CancelAtlasEdit()
    {
        if (atlasGesture is { MovingRoom: true } gesture)
            atlasOffsets[gesture.Room.Room.SceneName] = gesture.Offset;
        atlasGesture = null;
        atlasGround.CancelGesture();
        PresentAtlas();
    }

    private void UndoAtlasTerrain(object? sender, RoutedEventArgs args)
    {
        if (atlasOperation is not null) return;
        if (atlasGesture is null) atlasGround.Undo();
        else AtlasView.CancelPointer();
        if (atlasGround.Error is { } error) SetStatus(error);
        PresentAtlasOverlay();
    }
}
