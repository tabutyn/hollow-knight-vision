namespace HollowKnightVision.Windows.Core;

/// <summary>Offline full-screen search for menu geometry. Runtime tracking searches a smaller band.</summary>
internal static class MenuCalibrationSearch
{
    internal readonly record struct Hit(StencilRect Rect, double Confidence);
    private readonly record struct Candidate(int X, int Y, double Error);

    internal static Hit? Find(IEnumerable<MenuStencilCatalog.Variant> variants, ImageStencilPixels pixels,
        StencilRect expected, StencilRect? leftSelector, ref long candidates)
    {
        Hit? global = null, nearby = null, aligned = null;
        foreach (var variant in variants)
        {
            var kernel = variant.Kernel;
            int maxX = pixels.Width - kernel.Width, maxY = pixels.Height - kernel.Height;
            if (kernel.Samples.Count == 0 || maxX < 0 || maxY < 0) continue;
            var shortlist = Shortlist(kernel, pixels, maxX, maxY);
            candidates += (long)(maxX + 1) * (maxY + 1);
            var visited = new HashSet<int>();
            foreach (var candidate in shortlist)
                ScoreRegion(candidate.X, candidate.Y, 3, globalSearch: true);
            ScoreRegion((int)Math.Round(expected.X, MidpointRounding.AwayFromZero),
                (int)Math.Round(expected.Y, MidpointRounding.AwayFromZero), 24, globalSearch: false);
            candidates += visited.Count;

            void ScoreRegion(int centerX, int centerY, int radius, bool globalSearch)
            {
                for (int y = Math.Max(0, centerY - radius); y <= Math.Min(maxY, centerY + radius); y++)
                for (int x = Math.Max(0, centerX - radius); x <= Math.Min(maxX, centerX + radius); x++)
                {
                    if (!visited.Add(y * pixels.Width + x)) continue;
                    var rect = new StencilRect(x, y, kernel.Width, kernel.Height);
                    if (pixels.Compare(kernel, rect) is not { } comparison) continue;
                    var hit = new Hit(rect, comparison.Confidence(.82, 105));
                    var distance = Distance(rect, expected);
                    bool Prefer(Hit? previous, double margin) => previous is not { } old
                        || hit.Confidence > old.Confidence + margin
                        || hit.Confidence >= old.Confidence - .02 && distance < Distance(old.Rect, expected);
                    if (globalSearch && Prefer(global, .02)) global = hit;
                    if ((!globalSearch || distance <= 24) && Prefer(nearby, 0)) nearby = hit;
                    if (leftSelector is { } left && Aligned(left, rect)
                        && (aligned is null || hit.Confidence > aligned.Value.Confidence)) aligned = hit;
                }
            }
        }
        return aligned ?? (nearby is { Confidence: >= .4 } ? nearby : global);
    }

    private static List<Candidate> Shortlist(ImageStencilKernel kernel, ImageStencilPixels pixels, int maxX, int maxY)
    {
        // The Mac signature uses 24 high-contrast samples, spaced at least three pixels apart.
        var mean = kernel.Sum / kernel.Samples.Count;
        var signature = new List<ImageStencilKernel.Sample>(24);
        foreach (var sample in kernel.Samples.OrderByDescending(s => Math.Abs(s.Luma - mean)))
        {
            if (signature.TrueForAll(s => Math.Abs(sample.X - s.X) + Math.Abs(sample.Y - s.Y) >= 3))
                signature.Add(sample);
            if (signature.Count == 24) break;
        }
        const int limit = 192;
        var shortlist = new List<Candidate>(limit);
        int worstIndex = 0;
        double worstError = double.PositiveInfinity;
        for (int y = 0; y <= maxY; y++)
        for (int x = 0; x <= maxX; x++)
        {
            double error = 0;
            foreach (var sample in signature)
            {
                var rgb = pixels.Rgb(x + sample.X, y + sample.Y)!.Value;
                error += Math.Abs(sample.Red - rgb.Red) + Math.Abs(sample.Green - rgb.Green)
                    + Math.Abs(sample.Blue - rgb.Blue);
                if (error >= worstError) break;
            }
            if (error >= worstError) continue;
            var candidate = new Candidate(x, y, error);
            if (shortlist.Count < limit) shortlist.Add(candidate);
            else shortlist[worstIndex] = candidate;
            if (shortlist.Count < limit) continue;
            worstIndex = 0;
            for (int i = 1; i < shortlist.Count; i++)
                if (shortlist[i].Error > shortlist[worstIndex].Error) worstIndex = i;
            worstError = shortlist[worstIndex].Error;
        }
        return shortlist;
    }

    internal static double Distance(StencilRect a, StencilRect b) =>
        double.Hypot(a.MidX - b.MidX, a.MidY - b.MidY);

    internal static bool Aligned(StencilRect left, StencilRect right) =>
        Math.Abs(left.MidY - right.MidY) <= 8 && right.X > left.Right && right.Right - left.X <= 450;
}
