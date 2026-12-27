using System.Text.Json;

namespace HollowKnightVision.Windows.Core;

public sealed record AtlasWaypoint(Guid Id, string Scene, int Number, AtlasPoint World)
{
    public string Name => $"Waypoint {Number}";
    public BotAtlasObjective Objective => new(Scene, World, SavedFloor: true);

    public static AtlasPoint? SnapToGround(AtlasPoint point, double tolerance, HackerObjectivePlacement room)
    {
        if (tolerance is not (>= 0 and <= 10_000) || !double.IsFinite(point.X) || !double.IsFinite(point.Y)
            || room.Scale is not { X: > 0 and < double.PositiveInfinity, Y: > 0 and < double.PositiveInfinity }) return null;
        var localX = point.X - room.Offset.X;
        var localY = point.Y - room.Offset.Y;
        AtlasPoint? result = null;
        var best = double.PositiveInfinity;
        foreach (var floor in room.Graph.Floors)
        {
            var x = Math.Clamp(localX, floor.Left, floor.Right);
            var dx = localX - x;
            var dy = Math.Min(Math.Abs(localY - floor.Y), Math.Abs(localY - floor.Y - room.Graph.KnightHeight));
            var distance = dx * dx + dy * dy;
            if (distance > tolerance * tolerance || distance >= best) continue;
            best = distance;
            result = new(x / room.Scale.X, floor.Y / room.Scale.Y);
        }
        return result;
    }
}

/// <summary>Reads and writes the macOS waypoint document used by Gym practice.</summary>
public sealed class AtlasWaypointStore(string filePath)
{
    public const string Filename = "atlas-waypoints-v1.json";
    private const int MaximumBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string path = Path.GetFullPath(filePath);
    private sealed record Entry(Guid Id, string Scene, int Number, double[] World);

    public IReadOnlyList<AtlasWaypoint> Load()
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaximumBytes) throw new InvalidDataException("The saved waypoint file is too large.");
            var entries = JsonSerializer.Deserialize<Entry[]>(stream, Json);
            if (entries is null || entries.Any(entry => entry is null || entry.World is not { Length: 2 }))
                throw new InvalidDataException("The saved waypoint file is invalid.");
            var points = entries.Select(entry => new AtlasWaypoint(entry.Id, entry.Scene, entry.Number,
                new(entry.World[0], entry.World[1]))).ToArray();
            Validate(points);
            return points;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    public void Update(IReadOnlyList<AtlasWaypoint> previous, IReadOnlyList<AtlasWaypoint> points)
    {
        Validate(points);
        if (!Load().SequenceEqual(previous)) throw new InvalidOperationException("The saved waypoints changed. Reopen the Atlas before editing them.");
        var data = JsonSerializer.SerializeToUtf8Bytes(points.Select(point => new Entry(point.Id, point.Scene,
            point.Number, [point.World.X, point.World.Y])), Json);
        if (data.Length > MaximumBytes) throw new InvalidDataException("The saved waypoint file is too large.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static void Validate(IReadOnlyList<AtlasWaypoint> points)
    {
        if (points.Any(point => point.Id == Guid.Empty || point.Number <= 0 || string.IsNullOrWhiteSpace(point.Scene)
            || point.World is not { X: >= -1_000_000 and <= 1_000_000, Y: >= -1_000_000 and <= 1_000_000 })
            || points.Select(point => point.Id).Distinct().Count() != points.Count
            || points.Select(point => (point.Scene, point.Number)).Distinct().Count() != points.Count)
            throw new InvalidDataException("Invalid saved waypoints.");
    }
}
