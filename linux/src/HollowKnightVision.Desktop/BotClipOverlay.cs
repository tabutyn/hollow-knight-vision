using Avalonia;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal static class BotClipOverlay
{
    private static readonly Pen Authored = new(Brushes.SpringGreen, 2);
    private static readonly Pen Detected = new(Brushes.DeepSkyBlue, 2);
    private static readonly Pen Hazard = new(Brushes.Red, 2);
    private static readonly Pen Knight = new(Brushes.Gold, 2);
    private static readonly Pen Enemy = new(Brushes.Orange, 2);
    private static readonly Pen Cache = new(Brushes.Yellow, 2);
    private static readonly Pen Path = new(Brushes.MediumOrchid, 3);

    internal static string Describe(BotCaptureReviewFrame? frame)
    {
        if (frame is null) return "";
        var labels = new List<string>();
        if (frame.HasMaskedKnightEvidence) labels.Add("Knight occluded · Recovery candidate");
        else if (frame.Issues.Count > 0) labels.Add("Excluded frame · " + string.Join(", ", frame.Issues));
        if (frame.PathHint is { } hint && DirectionLength(hint) is > .001 and < double.PositiveInfinity)
            labels.Add("Purple arrow · Recorded route direction");
        if (frame.Blockade is { Mark.Direction: -1 or 1 } contact)
            labels.Add(contact.Mark.Direction == 1 ? "Orange marker · Blocked moving right" : "Orange marker · Blocked moving left");
        return string.Join(Environment.NewLine, labels);
    }

    internal static void Draw(DrawingContext context, Rect area, BotCaptureReviewFrame frame)
    {
        using var clip = context.PushClip(area);
        var features = frame.Features;
        var valid = features.Count == BotRecordingContract.LegacyWidth
            || features.Count == BotRecordingContract.FeatureNames.Count;
        var terrainPen = frame.Authored ? Authored : Detected;
        if (frame.Terrain is { Width: > 0 and < double.PositiveInfinity, Height: > 0 and < double.PositiveInfinity } terrain)
        {
            foreach (var floor in terrain.Floors) Stroke(FromTerrain(floor.MinimumX, floor.Y), FromTerrain(floor.MaximumX, floor.Y), terrainPen);
            foreach (var wall in terrain.Walls) Stroke(FromTerrain(wall.X, wall.BottomY), FromTerrain(wall.X, wall.TopY), terrainPen);
            foreach (var door in terrain.Doors ?? []) Stroke(FromTerrain(door.X1, door.Y1), FromTerrain(door.X2, door.Y2), Detected);
            foreach (var spike in terrain.Spikes ?? []) Stroke(FromTerrain(spike.X1, spike.Y1), FromTerrain(spike.X2, spike.Y2), Hazard);

            Point FromTerrain(double x, double y) => new(area.X + x / terrain.Width * area.Width,
                area.Bottom - y / terrain.Height * area.Height);
        }
        else if (valid)
        {
            for (var i = 16; i < 96; i += 5)
                if (features[i + 4] > 0)
                    Stroke(At(features[0] + features[i], features[1] + features[i + 2]),
                        At(features[0] + features[i + 1], features[1] + features[i + 2]), terrainPen);
            if (!frame.Authored && features.Count == BotRecordingContract.FeatureNames.Count)
                for (var i = 145; i <= 150; i += 5)
                    if (features[i + 4] == 1)
                        Stroke(At(features[0] + features[i], features[1] + features[i + 1]),
                            At(features[0] + features[i], features[1] + features[i + 2]), terrainPen);
        }

        foreach (var cache in frame.GeoCaches) Ring(cache, Cache);
        foreach (var cocoon in frame.LifebloodCocoons) Ring(cocoon, Detected);
        if (!valid) return;

        var hasKnight = features[4] > 0 && double.IsFinite(features[0]) && double.IsFinite(features[1]);
        if (hasKnight)
        {
            Box(At(features[0], features[1]), features[2], features[3], Knight);
            for (var i = 96; i < BotRecordingContract.LegacyWidth; i += 6)
                if (features[i + 5] > 0)
                    Box(At(features[0] + features[i], features[1] + features[i + 1]), features[i + 2], features[i + 3], Enemy);
        }
        if (frame.PathHint is { } hint && DirectionLength(hint) is > .001 and < double.PositiveInfinity)
        {
            var direction = new Vector(hint.Dx, -hint.Dy) / DirectionLength(hint);
            var origin = hasKnight ? At(features[0], features[1]) : area.Center;
            var end = origin + direction * (area.Width * .12);
            var arrow = Math.Max(5, area.Width * .018);
            var side = new Vector(direction.Y, -direction.X) * (arrow * .55);
            Stroke(origin, end, Path);
            Stroke(end - direction * arrow + side, end, Path);
            Stroke(end - direction * arrow - side, end, Path);
        }
        if (frame.Blockade is { Mark.Direction: -1 or 1 } barrier)
        {
            var x = features[0] + barrier.Dx;
            var y = features[1] + barrier.Dy;
            Stroke(At(x, y - .035), At(x, y + .035), Enemy);
            Stroke(At(x - .012, y + .035), At(x + .012, y + .035), Enemy);
        }

        Point At(double x, double y) => new(area.X + x * area.Width, area.Bottom - y * area.Width);

        void Stroke(Point first, Point second, Pen pen)
        {
            if (Finite(first) && Finite(second)) context.DrawLine(pen, first, second);
        }

        void Box(Point center, double width, double height, Pen pen)
        {
            if (!Finite(center) || !ValidSize(width, height)) return;
            var w = width * area.Width;
            var h = height * area.Width;
            context.DrawRectangle(null, pen, new Rect(center.X - w / 2, center.Y - h / 2, w, h));
        }

        void Ring(BotObjectBounds bounds, Pen pen)
        {
            var center = At(bounds.X, bounds.Y);
            if (Finite(center) && ValidSize(bounds.Width, bounds.Height))
                context.DrawEllipse(null, pen, center, Math.Max(3.5, bounds.Width * area.Width / 2),
                    Math.Max(3.5, bounds.Height * area.Width / 2));
        }
    }

    private static bool Finite(Point point) => double.IsFinite(point.X) && double.IsFinite(point.Y);
    private static bool ValidSize(double width, double height) =>
        width is > 0 and < double.PositiveInfinity && height is > 0 and < double.PositiveInfinity;
    private static double DirectionLength(BotRoadHint hint) => Math.Sqrt(hint.Dx * hint.Dx + hint.Dy * hint.Dy);
}
