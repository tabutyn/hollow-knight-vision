namespace HollowKnightVision.Windows.Core;

/// <summary>Follows one saved floor using the same route and actor as waypoint practice.</summary>
public sealed class BotWaypointPlayback(AtlasWaypoint waypoint, BotTraverseActor actor)
{
    private readonly BotObservationHistory history = new(actor.Version);
    private double lastAttempt = double.NegativeInfinity;
    private double lastDeadline;

    public bool WantsObservation(double capturedAt)
    {
        if (!double.IsFinite(capturedAt) || capturedAt - lastAttempt < BotRecordingContract.SampleInterval - .012) return false;
        lastAttempt = capturedAt;
        return true;
    }

    public (BotPlaybackUpdate Update, string? StopReason) Evaluate(BotCaptureObservation? row, HackerMatchedFrame? match,
        BotHackerVisit visit, InputButtons previous, double now)
    {
        if (match is null || row is null || row.Issues.Count != 0 || !BotObservationHistory.IsFresh(row, now))
            return Wait("Waiting for measured Hacker gameplay.");
        var sample = match.Sample;
        if (sample.SceneName != waypoint.Scene) return (new("Left the waypoint room."), "waypoint-left-room");
        if (row.MeasuredHealth is 0) return (new("The Knight died during the seek."), "waypoint-death");

        var size = new WorldSize(match.Capture.Image.Width, match.Capture.Image.Height);
        var camera = GroundTruthCameraTransform.FromSample(sample, match.SampleObservedAt, size);
        if (!visit.HasWaypointFloor || visit.ThinkingPosition is not { } position || camera is null
            || !AtlasPathPoint.TryQuantize(waypoint.World.X * camera.PixelsPerWorldUnitX,
                waypoint.World.Y * camera.PixelsPerWorldUnitY, out var floor))
            return Wait($"{waypoint.Name} has no walkable floor.");

        if (sample.Grounded && row.MeasuredHealth > 0 && position.Feet.DistanceTo(floor) <= position.ArrivalRadius)
            return (new($"Reached {waypoint.Name}."), "waypoint-arrived");
        var route = visit.ThinkingRoutes.FirstOrDefault(candidate => candidate.Road == row.RoadHint);
        if (route is null || route.Road is { Dx: 0, Dy: 0 }) return Wait($"No ground route to {waypoint.Name}.");

        if (now >= lastDeadline) Reset();
        if (history.Append(row, BotPolicyAction.FromButtons(previous), now) is not { } input)
            return Wait("Waiting for a fresh waypoint observation.");
        lastDeadline = Math.Min(now + .18, Math.Min(row.CapturedAt + BotRecordingContract.MaximumCaptureAge, row.AvailableAt + .25));
        if (lastDeadline <= now) return Wait("Waiting for a fresh waypoint observation.");
        var action = BotPolicyAction.FromPhysicalHeads(actor.Decide(input, route, position.Chart,
            position.Feet, position.ArrivalRadius, row.CaptureTimestamp));
        return (new($"{waypoint.Name} · {action.DisplayName}", new(action, lastDeadline)), null);
    }

    private (BotPlaybackUpdate, string?) Wait(string status)
    {
        Reset();
        return (new(status), null);
    }

    private void Reset()
    {
        history.Reset();
        actor.Reset();
        lastDeadline = 0;
    }
}
