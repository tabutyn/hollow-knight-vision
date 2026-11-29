using System.Text.Json.Serialization;

namespace HollowKnightVision.Windows.Core;

public sealed record GymWaypointContact(
    [property: JsonRequired] int Tick, [property: JsonRequired] int FeetXpx, [property: JsonRequired] int FeetYpx,
    [property: JsonRequired] int TargetXpx, [property: JsonRequired] int TargetYpx, [property: JsonRequired] int DistancePx);

public sealed record GymWaypointReceipt([property: JsonRequired] Guid Id, [property: JsonRequired] GymWaypointContact? Contact)
{
    public GymWaypointContact? Verify(Guid expectedId, int previousTick, int tick, int radius)
    {
        if (Id != expectedId)
            throw new InvalidDataException("The waypoint receipt belongs to another target.");
        if (Contact is not { } hit) return null;
        var distance = Math.Abs((long)hit.FeetXpx - hit.TargetXpx) + Math.Abs((long)hit.FeetYpx - hit.TargetYpx);
        if (hit.Tick <= previousTick || hit.Tick > tick || hit.DistancePx != distance || distance > radius)
            throw new InvalidDataException("The waypoint contact is outside the requested step or arrival region.");
        return hit;
    }
}
