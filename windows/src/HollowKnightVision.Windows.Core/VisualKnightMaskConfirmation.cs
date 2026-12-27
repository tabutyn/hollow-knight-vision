namespace HollowKnightVision.Windows.Core;

/// <summary>Confirms a weak Knight prediction using the visible dark eye inside the pale shell.</summary>
internal static class VisualKnightMaskConfirmation
{
    internal static ObjectDetection? Confirm(IReadOnlyList<ObjectDetection> detections, BgraFrame frame)
    {
        var knights = detections.Where(item => LabelingClassIdentity.CanonicalIdentifier(item.ClassIdentifier)
            == LiveObjectDetectionPostprocessor.Knight).ToArray();
        if (knights.Any(item => item.Confidence >= .5f)) return null;
        ObjectDetection? confirmed = null;
        foreach (var knight in knights)
        {
            if (knight.Confidence is not (>= .16f and < .5f)
                || SceneRegions.ImageRect(knight, frame.Width, frame.Height) is not { } box
                || box.MidX < .40 * frame.Width && box.MidY < .25 * frame.Height
                || !HasEye(frame, box)) continue;
            if (confirmed is not null) return null;
            confirmed = knight;
        }
        return confirmed;
    }

    private static bool HasEye(BgraFrame frame, StencilRect box)
    {
        if (box.Width < 8 || box.Height < 16 || box.Width > frame.Width * .14 || box.Height > frame.Height * .35)
            return false;
        var left = Math.Max(0, (int)Math.Ceiling(box.X));
        var right = Math.Min(frame.Width - 1, (int)Math.Floor(box.Right));
        var top = Math.Max(0, (int)Math.Ceiling(box.Y));
        var bottom = Math.Min(frame.Height - 1, (int)Math.Floor(box.Bottom));
        var horizontal = (int)Math.Ceiling(box.Width * .45);
        var vertical = (int)Math.Ceiling(box.Height * .16);
        var previousRun = (Start: -1, End: -1);
        for (var y = top + (int)(box.Height * .20); y <= Math.Min(bottom, top + (int)(box.Height * .68)); y++)
        {
            var current = (Start: -1, End: -1);
            for (var x = left + 2; x <= right - 2; x++)
            {
                if (!Dark(frame, x, y) || !Shell(x, y, -1, 0, horizontal) || !Shell(x, y, 1, 0, horizontal)
                    || !Shell(x, y, 0, -1, vertical) || !Shell(x, y, 0, 1, vertical)) continue;
                if (current.Start < 0 || x != current.End + 1) current.Start = x;
                current.End = x;
                if (current.End > current.Start && previousRun.End > previousRun.Start
                    && current.Start <= previousRun.End && previousRun.Start <= current.End) return true;
            }
            previousRun = current;
        }
        return false;

        bool Shell(int x, int y, int dx, int dy, int distance)
        {
            var consecutive = 0;
            for (var offset = 1; offset <= distance; offset++)
            {
                x += dx;
                y += dy;
                if (x < left || x > right || y < top || y > bottom) break;
                consecutive = Pale(frame, x, y) ? consecutive + 1 : 0;
                if (consecutive == 2) return true;
            }
            return false;
        }
    }

    private static bool Dark(BgraFrame frame, int x, int y)
    {
        var pixel = frame.Row(y).Slice(4 * x, 3);
        return pixel[2] + 2 * pixel[1] + pixel[0] < 400;
    }

    private static bool Pale(BgraFrame frame, int x, int y)
    {
        var pixel = frame.Row(y).Slice(4 * x, 3);
        var low = Math.Min(pixel[0], Math.Min(pixel[1], pixel[2]));
        var high = Math.Max(pixel[0], Math.Max(pixel[1], pixel[2]));
        return low >= 155 && high - low <= 72;
    }
}
