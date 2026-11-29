using System.Text.Json;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Windows.Host;

internal sealed record GymSavedWaypoint(int Number, Guid Id, string Scene, double[] World)
{
    internal BotAtlasObjective Objective()
    {
        if (Number <= 0 || Id == Guid.Empty || string.IsNullOrWhiteSpace(Scene) || World is not { Length: 2 }
            || World.Any(value => !double.IsFinite(value) || Math.Abs(value) > 1_000_000))
            throw new InvalidDataException("Invalid saved waypoint.");
        return new BotAtlasObjective(Scene, new(World[0], World[1]), SavedFloor: true);
    }
}

internal sealed record GymWaypointReading(string Status, IReadOnlyList<string> Issues, bool PathReachable = false,
    int? RadiusPx = null, int? DistancePx = null, double? Scale = null, double[]? Feet = null,
    bool AtEndpoint = false, GymWaypointContact? Contact = null, float[]? Input = null, int[]? Buttons = null,
    bool Mirrored = false, bool Sampling = false, bool Frontier = false, bool HasPosition = false,
    double[]? Next = null, double[]? Hint = null, double? PathProgress = null, double? PathAlignment = null);

/// <summary>One local episode. Arrival is independent of decision cadence and uses the receiver's grounded contact.</summary>
internal sealed class GymWaypointEpisode
{
    private readonly int version;
    private readonly BotTraverseActor? actor;
    private readonly BotHackerVisit visit;
    private readonly BotObservationHistory history;
    private readonly string inputFrame;
    private readonly bool directional, frontiers;
    private Guid? session, targetId;
    private BotAtlasObjective? priorObjective;
    private int lastTick = -1;
    private int? requestedRadius;
    private double? lastTime;
    private bool mirrored;

    internal GymWaypointEpisode(int version, string labels, string? links, AtlasPoint? fixedGoal, BotTraverseActor? actor,
        bool directional, string inputFrame, bool frontiers = false)
    {
        if (directional && version is not (14 or 17) || actor is not null && (!directional || actor.Version != version))
            throw new InvalidDataException("The Traverse actor and observation schema must match.");
        if (inputFrame is not ("routeRelative" or "frontierRelative"))
            throw new InvalidDataException("Unknown Traverse input frame.");
        this.version = version;
        this.actor = actor;
        this.directional = directional;
        this.frontiers = frontiers;
        this.inputFrame = actor?.InputFrame ?? inputFrame;
        history = new BotObservationHistory(version);
        visit = GymHackerRoute.LoadVisit(labels, links, fixedGoal, includeRoutes: true);
    }

    private void ResetHistory()
    {
        history.Reset();
        actor?.Reset();
        lastTime = null;
        mirrored = false;
    }

    internal GymWaypointReading Observe(ReceiverGroundTruthSample sample, int ticks, int health, int[] previous,
        GymSavedWaypoint? point, bool encodeAtArrival)
    {
        var objective = point?.Objective();
        var switched = point?.Id != targetId || objective != priorObjective;
        var fourButtons = previous is { Length: 4 } && previous.Select((v, i) => v >= 0 && v < BotRecordingContract.ActionSizes[i]).All(v => v);
        if (sample is null || sample.Version != ReceiverProtocol.ControlVersion || sample.Type != "groundTruth"
            || sample.SessionId == Guid.Empty || session.HasValue && session != sample.SessionId || !sample.HasFiniteCoordinates()
            || ticks is < 0 or > 10_000_000 || ticks < lastTick || ticks == lastTick && !switched
            || health is < 0 or > 32 || !fourButtons && !BotTraverseActor.ValidButtons(previous))
            throw new InvalidDataException("Invalid waypoint episode, tick or previous controls.");
        var stepStart = lastTick;
        // The receiver used the previous decision's radius and projection. The
        // camera or Knight may be unmeasurable again at the decision boundary.
        var contact = !switched && point is not null && requestedRadius is { } radius
            ? sample.WaypointArrival?.Verify(point.Id, stepStart, ticks, radius) : null;
        var reachedDuringStep = contact is not null && health > 0 && point?.Scene == sample.SceneName;
        requestedRadius = null;
        if (switched) ResetHistory();
        targetId = point?.Id;
        priorObjective = objective;
        session = sample.SessionId;
        lastTick = ticks;
        var action = switched ? default : new BotPolicyAction(previous[0], previous[1], previous[2], previous[3]);
        var now = ticks / 60d;
        GymWaypointReading Missing(string status, IReadOnlyList<string>? issues = null)
        {
            ResetHistory();
            return new(reachedDuringStep ? "arrived" : status, issues ?? [status], reachedDuringStep,
                Contact: reachedDuringStep ? contact : null);
        }
        if (sample.ProjectionPixelWidth is not (>= 2 and <= 8192) || sample.ProjectionPixelHeight is not (>= 2 and <= 8192))
            return Missing("missing-camera");
        var size = new WorldSize(sample.ProjectionPixelWidth.Value, sample.ProjectionPixelHeight.Value);
        if (GroundTruthCameraTransform.FromSample(sample, now, size) is not { } camera) return Missing("missing-camera");
        if (point is not null && camera.SceneName != point.Scene) return Missing("left-room");
        var row = visit.Observe(size, HackerFrameSynchronizer.Key(sample.UnityFrame), sample,
            new BotCaptureTiming(now, now, 1, 1, 0), action.Buttons, ticks, health, objective, automaticObjective: frontiers && point is null);
        if (row is null) return Missing("missing-measurement");
        if (row.Issues.Count != 0) return Missing("missing-measurement", row.Issues);
        var position = visit.ThinkingPosition;
        var route = visit.ThinkingRoutes.FirstOrDefault(r => r.Road == row.RoadHint);
        var result = new GymWaypointReading("acting", [], visit.ObjectiveReachable, PathProgress: row.PathProgress,
            PathAlignment: row.PathAlignment, HasPosition: position.HasValue);
        if (objective is not null)
        {
            if (!visit.HasWaypointFloor || position is not { } pos ||
                !AtlasPathPoint.TryQuantize(objective.WorldPosition.X * camera.PixelsPerWorldUnitX,
                    objective.WorldPosition.Y * camera.PixelsPerWorldUnitY, out var ground))
                return Missing("no-target-floor");
            var distance = pos.Feet.DistanceTo(ground);
            var endpoint = sample.Grounded && health > 0 && distance <= pos.ArrivalRadius;
            requestedRadius = pos.ArrivalRadius;
            var arrived = endpoint || reachedDuringStep;
            result = result with { Status = arrived ? "arrived" : "acting", RadiusPx = pos.ArrivalRadius,
                DistancePx = distance, Scale = camera.PixelsPerWorldUnitX, AtEndpoint = endpoint, Contact = contact,
                PathReachable = route is not null || arrived,
                Feet = [pos.Feet.X / camera.PixelsPerWorldUnitX, pos.Feet.Y / camera.PixelsPerWorldUnitY] };
            if (arrived && !encodeAtArrival) return result;
            if (!arrived && (route is null || route.Road.Dx == 0 && route.Road.Dy == 0))
            {
                ResetHistory();
                return result with { Status = "no-ground-route", Issues = ["no-waypoint-route"], PathReachable = false };
            }
        }
        var vector = history.Append(row, action, now);
        if (vector is null) return result with { Status = "missing-input" };
        var continuous = lastTime is { } last && now - last is > 0 and <= BotRecordingContract.MaximumCaptureAge;
        mirrored = directional && BotTraverseActor.ShouldReflect(row.RoadHint, inputFrame, continuous, mirrored);
        lastTime = now;
        int[]? buttons = null;
        if (actor is not null)
            buttons = route is not null && (route.Road.Dx != 0 || route.Road.Dy != 0) && position is { } nav
                ? actor.Decide(vector, route, nav.Chart, nav.Feet, nav.ArrivalRadius, now) : actor.Greedy(vector);
        return result with { Input = mirrored ? BotTraverseActor.Reflect(vector, version) : vector, Buttons = buttons,
            Mirrored = mirrored, Sampling = actor?.Sampling == true, Frontier = row.RoadHint?.Frontier == true,
            Next = route is null ? null : [route.Waypoint.X / camera.PixelsPerWorldUnitX, route.Waypoint.Y / camera.PixelsPerWorldUnitY],
            Hint = route is null ? null : [route.Road.Dx, route.Road.Dy] };
    }
}

public static class WaypointGymEvaluator
{
    private sealed record Frame(ReceiverGroundTruthSample Sample, int Ticks, int Health, int[] Previous, int Target);

    public static void Run(string labels, string links, string points, string actorPath, ulong seed, TextReader input, TextWriter output)
    {
        var actor = BotTraverseActor.Load(actorPath, seed);
        var episode = new GymWaypointEpisode(actor.Version, labels, links, null, actor, true, actor.InputFrame);
        using var file = File.OpenRead(points);
        if (file.Length > 1024 * 1024) throw new InvalidDataException("Waypoint document is too large.");
        var saved = JsonSerializer.Deserialize<GymSavedWaypoint[]>(file, HackerGymObservationEncoder.Json);
        if (saved is not { Length: > 0 } || saved.Any(p => p is null) || saved.Select(p => p.Id).Distinct().Count() != saved.Length
            || saved.Select(p => p.Number).Distinct().Count() != saved.Length) throw new InvalidDataException("Invalid numbered waypoints.");
        foreach (var point in saved) point.Objective();
        var goals = saved.ToDictionary(p => p.Number);
        while (input.ReadLine() is { } line)
        {
            var frame = HackerGymObservationEncoder.Read<Frame>(line);
            if (!goals.TryGetValue(frame.Target, out var goal) || !BotTraverseActor.ValidButtons(frame.Previous))
                throw new InvalidDataException("Invalid waypoint number or previous physical controls.");
            var r = episode.Observe(frame.Sample, frame.Ticks, frame.Health, frame.Previous, goal, encodeAtArrival: false);
            HackerGymObservationEncoder.Write(output, new { r.Status, r.Feet, r.DistancePx, r.Scale, r.RadiusPx,
                r.Buttons, r.Sampling, r.Next, r.Hint, r.Issues, r.Contact });
        }
    }
}
