using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HollowKnightVision.Windows.Core;

/// <summary>Exchanges the macOS room manifest and its PNG tiles with the shared Atlas.</summary>
internal static class MacHackerAtlasArchive
{
    private const string Filename = "hacker.json";
    private const int ManifestLimit = 16 * 1024 * 1024;
    private const int TileLimit = 4 * 1024 * 1024;
    private static readonly DateTimeOffset SwiftReferenceDate = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Manifest(int Version, Room[] Rooms, Dictionary<string, double[]> Anchors,
        Doorway[] Connections, [property: JsonPropertyName("floorAlignedConnectionIDs")] Guid[] FloorAlignedConnectionIds,
        [property: JsonRequired] long RegistrationCount, [property: JsonRequired] double CreatedAt,
        SaveProfileAtlas? Profile, Dictionary<Guid, double[]>? RoomPositionOverrides);
    private sealed record Room(Guid Id, string SceneName, double[] Position, double[][] Bounds, Tile[] Tiles,
        Calibration? PathCalibration);
    private sealed record Calibration(string Scene, double[] Origin, double[] Scale);
    private sealed record Tile([property: JsonRequired] long Id, string Filename, double[][] Bounds);
    private sealed record Doorway(Guid Id, [property: JsonPropertyName("fromRoomID")] Guid FromRoomId,
        [property: JsonPropertyName("toRoomID")] Guid ToRoomId, string FromSide, string ToSide,
        double FromCoordinate, double ToCoordinate);
    private sealed record SavedState(Guid Id, string Name, double CreatedAt, SaveProfileAtlas? Profile);

    internal static string? ManifestPath(string path)
    {
        if (Directory.Exists(path))
        {
            var manifest = Path.Combine(path, Filename);
            if (File.Exists(manifest)) return manifest;
            var world = Path.Combine(path, "world", Filename);
            return File.Exists(world) ? world : null;
        }
        return Path.GetFileName(path).Equals(Filename, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    internal static void WriteState(string path, HackerAtlasArchive archive, SaveProfileAtlas? profile, CancellationToken token)
    {
        HackerAtlasArchiveStore.ValidatePortableArchive(archive, profile);
        if (archive.Rooms.Count == 0 || archive.Rooms.Any(room => room.Tiles.Count == 0))
            throw new InvalidDataException("Map a room before exporting a macOS Hacker Atlas state.");

        var id = Guid.NewGuid();
        var prefix = id.ToString("D").ToUpperInvariant();
        var world = prefix + "/world/";
        var pathName = Path.GetFullPath(path);
        var name = Path.GetFileNameWithoutExtension(pathName).Trim();
        if (name.Length == 0) throw new ArgumentException("Give the exported Atlas state a name.");
        var state = new SavedState(id, name, SecondsSinceReference(DateTimeOffset.UtcNow), profile);
        Directory.CreateDirectory(Path.GetDirectoryName(pathName)!);
        var staged = pathName + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var rooms = new List<Room>(archive.Rooms.Count);
                foreach (var room in archive.Rooms)
                {
                    token.ThrowIfCancellationRequested();
                    var tiles = new List<Tile>(room.Tiles.Count);
                    foreach (var tile in room.Tiles)
                    {
                        token.ThrowIfCancellationRequested();
                        var size = LiveTiledAtlas.TileSize;
                        if (tile.Image.Width != size || tile.Image.Height != size)
                            throw new InvalidDataException("Invalid Hacker Atlas tile dimensions.");
                        var filename = FormattableString.Invariant($"{room.Id:D}-{tiles.Count}.png");
                        using var png = zip.CreateEntry(world + filename, CompressionLevel.NoCompression).Open();
                        png.Write(PngWriter.Encode(tile.Image));
                        var bounds = new StencilRect((double)tile.Coordinate.X * size, (double)tile.Coordinate.Y * size, size, size);
                        tiles.Add(new(tiles.Count, filename, SwiftBounds(bounds)));
                    }
                    var projection = room.TerrainProjection;
                    var calibration = projection is null ? null : new Calibration(room.SceneName,
                        SwiftPoint(projection.LocalOrigin), SwiftPoint(projection.PixelsPerWorldUnit));
                    rooms.Add(new(room.Id, room.SceneName, SwiftPoint(room.Position), SwiftBounds(room.ContentBounds),
                        tiles.ToArray(), calibration));
                }

                var layout = Layout(archive.Rooms, archive.Connections);
                var overrides = new Dictionary<Guid, double[]>();
                foreach (var room in archive.Rooms)
                {
                    if (!archive.RoomOffsets.TryGetValue(room.SceneName, out var offset)) continue;
                    var automatic = layout.Positions.GetValueOrDefault(room.Id, room.Position);
                    overrides.Add(room.Id, SwiftPoint(new(automatic.X + offset.X, automatic.Y + offset.Y)));
                }
                var doorways = archive.Connections.Select(edge => new Doorway(edge.Id, edge.FromRoomId,
                    edge.ToRoomId, edge.FromSide.ToString().ToLowerInvariant(), edge.ToSide.ToString().ToLowerInvariant(),
                    edge.FromCoordinate, edge.ToCoordinate)).ToArray();
                var manifest = new Manifest(1, rooms.ToArray(),
                    archive.Rooms.ToDictionary(room => room.SceneName, room => SwiftPoint(room.CameraAnchor), StringComparer.Ordinal),
                    doorways, archive.Connections.Where(edge => edge.HasGroundedAlignment).Select(edge => edge.Id).ToArray(),
                    archive.RegistrationCount, SecondsSinceReference(archive.CreatedAt), profile, overrides);
                WriteJson(zip, world + Filename, manifest);
                WriteJson(zip, prefix + "/state.json", state);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staged, pathName, overwrite: false);
        }
        finally
        {
            try { File.Delete(staged); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static ZipArchiveEntry? FindManifest(ZipArchive zip)
    {
        var matches = zip.Entries.Where(entry => entry.Name.Equals(Filename, StringComparison.OrdinalIgnoreCase)
            && !entry.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length > 1) throw new InvalidDataException("The ZIP contains several macOS Hacker Atlas manifests.");
        return matches.SingleOrDefault();
    }

    internal static (HackerAtlasArchive Archive, SaveProfileAtlas? Profile) Read(string manifest, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        return Convert(ReadLocal(manifest, ManifestLimit), (name, limit) => ReadLocal(Path.Combine(directory, name), limit), token);
    }

    internal static (HackerAtlasArchive Archive, SaveProfileAtlas? Profile) Read(ZipArchive zip, ZipArchiveEntry manifest,
        CancellationToken token)
    {
        var prefix = manifest.FullName[..^manifest.Name.Length];
        if (prefix.Length > 0 && prefix.TrimEnd('/').Split('/').Any(part => part is "" or "." or ".." || part.Contains('\\')))
            throw new InvalidDataException("Invalid macOS Hacker Atlas folder in the ZIP.");
        var entries = zip.Entries.ToLookup(entry => entry.FullName, StringComparer.Ordinal);
        return Convert(ReadEntry(manifest, ManifestLimit), ReadTile, token);

        byte[] ReadTile(string name, int limit)
        {
            var matches = entries[prefix + name].Take(2).ToArray();
            if (matches.Length != 1) throw new InvalidDataException($"Missing or repeated macOS Atlas tile {name}.");
            return ReadEntry(matches[0], limit);
        }
    }

    private static (HackerAtlasArchive Archive, SaveProfileAtlas? Profile) Convert(byte[] metadata,
        Func<string, int, byte[]> read, CancellationToken token)
    {
        var manifest = JsonSerializer.Deserialize<Manifest>(metadata, Json);
        if (manifest is not { Version: 1, Rooms: not null, Anchors: not null, Connections: not null,
                FloorAlignedConnectionIds: not null } || !double.IsFinite(manifest.CreatedAt))
            throw new InvalidDataException("Invalid macOS Hacker Atlas manifest.");
        var createdAt = SwiftReferenceDate.AddSeconds(manifest.CreatedAt);
        var usedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rooms = new List<HackerAtlasArchivedRoom>(manifest.Rooms.Length);
        foreach (var room in manifest.Rooms)
        {
            token.ThrowIfCancellationRequested();
            if (room is null || string.IsNullOrWhiteSpace(room.SceneName) || room.Tiles is not { Length: > 0 }
                || !manifest.Anchors.TryGetValue(room.SceneName, out var anchor))
                throw new InvalidDataException("A macOS Hacker Atlas room is missing its anchor or tiles.");
            var position = Point(room.Position);
            var bounds = Bounds(room.Bounds);
            HackerTerrainProjection? projection = null;
            if (room.PathCalibration is { } calibration)
            {
                if (calibration.Scene != room.SceneName)
                    throw new InvalidDataException("The macOS room calibration belongs to another scene.");
                projection = new(Point(calibration.Scale), Point(calibration.Origin));
            }
            var tiles = new List<HackerAtlasArchivedTile>(room.Tiles.Length);
            foreach (var tile in room.Tiles)
            {
                token.ThrowIfCancellationRequested();
                if (tile?.Filename is not { Length: > 0 } name || name.IndexOfAny(['/', '\\', ':']) >= 0
                    || !Path.GetExtension(name).Equals(".png", StringComparison.OrdinalIgnoreCase) || !usedFiles.Add(name))
                    throw new InvalidDataException("Invalid or repeated macOS Atlas tile filename.");
                var placement = Bounds(tile.Bounds);
                var gridX = placement.X / LiveTiledAtlas.TileSize;
                var gridY = placement.Y / LiveTiledAtlas.TileSize;
                if (placement.Width != LiveTiledAtlas.TileSize || placement.Height != LiveTiledAtlas.TileSize
                    || gridX != Math.Truncate(gridX) || gridY != Math.Truncate(gridY))
                    throw new InvalidDataException("A macOS Atlas tile is off the shared raster grid.");
                var tileImage = BgraPngReader.Decode(read(name, TileLimit), 0, DateTimeOffset.UnixEpoch,
                    LiveTiledAtlas.TileSize, LiveTiledAtlas.TileSize, out _);
                tiles.Add(new(new(checked((int)gridX), checked((int)gridY)), tileImage));
            }
            rooms.Add(new(room.Id, room.SceneName, position, Point(anchor), projection, bounds, tiles));
        }
        var aligned = manifest.FloorAlignedConnectionIds.ToHashSet();
        var edges = manifest.Connections.Select(edge => edge is null
            ? throw new InvalidDataException("Missing macOS Atlas doorway.")
            : new HackerRoomConnection(edge.Id, edge.FromRoomId, edge.ToRoomId, Side(edge.FromSide), Side(edge.ToSide),
                edge.FromCoordinate, edge.ToCoordinate) { HasGroundedAlignment = aligned.Contains(edge.Id) }).ToArray();
        if (!aligned.IsSubsetOf(edges.Select(edge => edge.Id)))
            throw new InvalidDataException("A macOS Atlas doorway alignment has no matching connection.");
        var offsets = new Dictionary<string, AtlasPoint>(StringComparer.Ordinal);
        var archive = new HackerAtlasArchive(rooms, edges, offsets, manifest.RegistrationCount, createdAt);
        HackerAtlasArchiveStore.ValidatePortableArchive(archive, manifest.Profile);
        if (manifest.RoomPositionOverrides is { Count: > 0 } overrides)
        {
            var layout = Layout(rooms, edges);
            var byId = rooms.ToDictionary(room => room.Id);
            foreach (var (id, position) in overrides)
            {
                if (!byId.TryGetValue(id, out var room))
                    throw new InvalidDataException("A macOS room placement refers to a missing room.");
                var absolute = Point(position);
                var automatic = layout.Positions.GetValueOrDefault(id, room.Position);
                var offset = new AtlasPoint(absolute.X - automatic.X, absolute.Y - automatic.Y);
                if (!double.IsFinite(offset.X) || !double.IsFinite(offset.Y))
                    throw new InvalidDataException("Invalid macOS room offset.");
                offsets.Add(room.SceneName, offset);
            }
        }
        return (archive, manifest.Profile);
    }

    private static HackerRoomLayout Layout(IEnumerable<HackerAtlasArchivedRoom> rooms, IReadOnlyList<HackerRoomConnection> edges)
    {
        var layoutRooms = rooms.OrderBy(room => room.SceneName, StringComparer.Ordinal)
            .Select(room => new HackerAtlasRoom(room.Id, room.SceneName, room.Position,
                new(room.ContentBounds.X, room.ContentBounds.Y, room.ContentBounds.Width, room.ContentBounds.Height))).ToArray();
        return HackerRoomLayout.Make(layoutRooms, edges);
    }

    private static double SecondsSinceReference(DateTimeOffset date) => (date - SwiftReferenceDate).TotalSeconds;
    private static double[] SwiftPoint(AtlasPoint point) => [point.X, point.Y];
    private static double[][] SwiftBounds(StencilRect bounds) => [[bounds.X, bounds.Y], [bounds.Width, bounds.Height]];

    private static void WriteJson<T>(ZipArchive zip, string name, T value)
    {
        using var stream = zip.CreateEntry(name).Open();
        JsonSerializer.Serialize(stream, value, Json);
    }

    private static AtlasPoint Point(double[]? point) =>
        point is [var x, var y] && double.IsFinite(x) && double.IsFinite(y)
            ? new(x, y) : throw new InvalidDataException("Invalid point in the macOS Hacker Atlas.");

    private static StencilRect Bounds(double[][]? rectangle)
    {
        if (rectangle is not [var origin, var size]) throw new InvalidDataException("Missing macOS Atlas bounds.");
        var point = Point(origin);
        var extent = Point(size);
        if (extent.X <= 0 || extent.Y <= 0) throw new InvalidDataException("Invalid macOS Atlas bounds.");
        return new(point.X, point.Y, extent.X, extent.Y);
    }

    private static HackerRoomSide Side(string name) => name switch
    {
        "left" => HackerRoomSide.Left, "right" => HackerRoomSide.Right,
        "top" => HackerRoomSide.Top, "bottom" => HackerRoomSide.Bottom,
        _ => throw new InvalidDataException("Invalid macOS Atlas doorway side.")
    };

    private static byte[] ReadLocal(string path, int limit)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("A macOS Atlas manifest or tile is linked outside the archive.");
        using var stream = File.OpenRead(path);
        return ReadBytes(stream, stream.Length, limit);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, int limit)
    {
        using var stream = entry.Open();
        return ReadBytes(stream, entry.Length, limit);
    }

    private static byte[] ReadBytes(Stream stream, long length, int limit)
    {
        if (length <= 0 || length > limit) throw new InvalidDataException("A macOS Atlas entry has an invalid size.");
        var data = new byte[(int)length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing data in a macOS Atlas entry.");
        return data;
    }
}
